# Conversation Context Operations

Threadsmith preserves bounded cross-turn continuity without replaying an unbounded transcript. The host archives sanitized accepted user requests and visible assistant responses, including a response followed by another model round for late advisory feedback. When the host records a completed or failed execution outcome, it also archives one compact, sanitized host-authored assistant receipt with the original request, reported status, changed files, behavior summary, any recorded validation evidence, rollback availability, and final diff reference. Ordinary completion does not run validation, and missing evidence is not a passed check. Its JSON text is historical data, never repository memory or instruction; a failed receipt can still list changed files, so its reported status remains authoritative. Recent exchanges pair requests and responses from the same run and are ordered by completion. New clones preserve these associations under fresh run IDs; older cloned archives retain their original adjacent pairs where run associations were not preserved. Hidden reasoning, provider payloads, raw tool output, and extension/provider types never enter durable conversation state.

## Modes

Visible assistant text is archived once when each model stream ends, including tool-call responses and partial output before cancellation or provider failure. This preserves saved replies for resume without treating an interrupted response as a successful run. Recent-turn assembly keeps the original request, steering, and saved responses together by run. The active run's own archive is excluded from prior-turn history because its live continuation already supplies that content. Existing mode, age, count, and token limits still apply.

The compiled default is `ConversationAware`.

| Mode | Current turn | Recent complete turns | Explicit repository memories |
|---|---:|---:|---:|
| `ConversationAware` | Yes | Bounded by age, count, and tokens | Yes |
| `GovernedMemoryOnly` | Yes | No | Yes |
| `Stateless` | Yes | No | No |

Changing mode affects the next request and does not delete archive, memory, provenance, or summaries.

Interactive commands:

```text
/context mode
/context mode conversation-aware
/context mode governed-memory
/context mode stateless
/context inspect
/context map
/context compact
```

`/context map` explains the latest actual prepared MAIN request using captured sizes. It opens a large modal with ordered source bars, aggregate category shares, and model-window usage. Double-click MAIN's top-right Context meter to open the same view, including during execution; mouse capture must be enabled (F12).

The view freezes when opened. Reopen it to see a later tool round or compacted request. It never assembles a preview, reloads instruction files, retrieves memories, or invokes a model. Old/resumed sessions can lack this transient detail until a new request is prepared. The captured model and window remain tied to that request even if you subsequently change settings. Submission is labeled only after the normal transport observer confirms it.

Headless integrations use the same host-owned contracts:

- `SetConversationContextModeCommand`
- `GetConversationStateCommand`
- `GetContextInspectionCommand`
- `RequestConversationCompactionCommand` (retired; returns actionable guidance)

`HeadlessShell.WriteContextInspectionAsync` emits the shared inspection projection as stable JSON.

## Repository-scoped memory

Memories are concise notes saved in the current repository's ignored `.threadsmith/threadsmith.db`. They survive `/new`, `/resume`, clone, and restart for that repository, and are shared by its local sessions. They are not tracked by Git or shared with other repositories.

Ask Threadsmith to remember a durable preference, correction, or project detail, and the model can call the single `memories` tool. You can also manage notes directly:

```text
/memory remember [--type standingPreference|situational] <text>
/memory list
/memory inspect <memory-id>
/memory update <memory-id> [--type standingPreference|situational] <replacement-text>
/memory forget <memory-id>
```

`supersede` is a compatibility alias for `update`: it now corrects the same ID rather than creating an inactive audit copy. `validate`, old category arguments, and validity filters are retired and return migration guidance. Both terminal frontends and headless commands use the same service. Interactive `/memory` and `/memory list` open a native TUIKit tabbed modal with ID, origin, and wrapped memory-text columns. Ownership takes precedence: Intelligence-owned notes appear under **Intelligence**, regardless of memory type; Ordinary-owned notes appear under **Preferences** or **Situational** according to type. Use Tab or Left/Right to switch tabs, Up/Down to select a memory, PageUp/PageDown to scroll, Home/End to reach the beginning/end, F2 to show full IDs, and Escape to close. Enter or F4 edits the selected memory; Delete removes it. The text-only edit modal shares Composer selection, Ctrl+A, Ctrl+C/X/V, Delete, undo/redo, and Insert/Overwrite editing. Tab moves between the text editor, **Save Changes**, and **Cancel, No Changes**; Ctrl+S saves. Save is disabled until the text changes. Cancel or Escape discards edits without confirmation. Failed saves retain the draft and display the error; updates carry the observed revision to reject stale edits. Edits and deletions work for every tab, preserve ownership, and refresh the list in place. Mouse tab selection and wheel scrolling follow the terminal mouse-capture setting. Text-only surfaces retain the list output. `/memory inspect <id>` also shows creation/update times, inclusion count, last inclusion, and embedding identity or unavailability. Headless list output includes the entry metadata. Embedding vector components are excluded from headless JSON and terminal output.

New and updated text must fit `tools:config:memories:maximumTextCharacters` (default 2,000 characters) after sanitization and the local model's 256-token complete sequence limit, including boundary tokens. Shorten an oversized note; Threadsmith never saves full text with an embedding of only its beginning. Exact normalized duplicates return the existing ID, unchanged updates do nothing, and an update duplicating another note reports that note's ID without merging. If another caller changes a note while an update is being prepared, the update reports a conflict; inspect the current note and retry. Case and meaningful interior whitespace are preserved. Removing a note deletes current search/usage state; already transmitted context and historical conversation records remain historical.

Embedding upgrades preserve note IDs, text, content revisions, and usage history. On the next semantic lookup, vectors from an older embedding space are rebuilt locally against the current text. Notes that no longer fit the encoder remain inspectable and lexically searchable through explicit search, but cannot qualify for automatic recall; shorten them with `update` to restore semantic search. The current encoder counts four boundary tokens within its 256-token limit, leaving up to 252 content tokens.

By default, at most twenty notes are stored across both types, and zero to three relevant situational notes enter each request in addition to all standing preferences. Automatic situational recall, for both Ordinary and Intelligence ownership, requires a valid compatible embedding with cosine similarity strictly greater than the effective partition-specific `Recall:SemanticMinimum` before candidate limits or reranking. The default remains `0.47`. The existing reciprocal-rank fusion uses lexical evidence for admitted candidates; lexical scores and exact, fuzzy, or concept-only matches cannot independently admit a memory. Disabled or failed reranking uses only this admitted pool. Semantic unavailability returns no automatic situational memories. Explicit search, reconciliation, and standing preferences keep their existing behavior. Mode, sensitivity, and token budgets still apply after retrieval. Unrelated notes need not appear. `/context inspect` separates selection and final budget inclusion from actual-submission receipt outcomes, and reports branch contributions, query truncation, cache reuse, and fallback. Listing or previewing context does not count as inclusion; repeated tool rounds count once per user turn/content revision. Receipt retention follows the run’s recorded repository database bindings, including a repository switch during the run, so pruning an old run also removes its bound receipt records.

Memories are either **situational** or **standing preferences**. New and older unspecified memories are situational; an update without `--type` preserves its existing type. Situational memory is best-effort recall. Standing preferences are included on every non-`Stateless` request while memory is enabled: they bypass hybrid retrieval, reranking, and the situational count cap, reserve required context, and are never silently dropped for token pressure. If they cannot fit, the request fails normally for insufficient capacity. At capacity, older/disused notes may be evicted, with the same policy for manual and model notes. Meaningful adds/corrections receive a seven-day recency window when older candidates exist; if all notes are new, the oldest can still be evicted. Put instructions that must always apply in `AGENTS.md`. Routine conversation, approvals, mutations, rollback, and completion do not automatically create notes, and repository edits do not automatically invalidate them.

Configure these settings through ordinary machine, user, repository, session, CLI, and `THREADSMITH_` environment layering:

```json
{
  "tools": {
    "config": {
      "memories": {
        "MaxNumberOfRepoMemories": 20,
        "standingPreferenceWarningThreshold": 3,
        "Recall": {
          "MaximumResults": 3,
          "SemanticMinimum": 0.47,
          "RerankerEnabled": false,
          "RerankerCandidateLimit": 8,
          "Concepts": {
            "Enabled": false,
            "CandidateLimit": 4
          },
          "Fuzzy": {
            "Enabled": false,
            "MaximumDistance": 1
          },
          "Lexical": {
            "MaximumExpansionsPerTerm": 3,
            "MaximumExpansions": 16
          }
        },
        "Reconciliation": {
          "Enabled": false,
          "SemanticMinimum": 0.47,
          "RerankerEnabled": true,
          "RerankerCandidateLimit": 20,
          "Concepts": {
            "Enabled": true,
            "CandidateLimit": 4
          },
          "Fuzzy": {
            "Enabled": false,
            "MaximumDistance": 1
          },
          "Lexical": {
            "MaximumExpansionsPerTerm": 3,
            "MaximumExpansions": 16
          }
        }
      }
    }
  }
}
```

Storage capacity must be positive; the situational context limit may be zero to disable situational retrieval and cannot effectively exceed storage capacity. A lower capacity is enforced only when the next repository bind/configuration refresh succeeds. Failed repository opens preserve the target repository's stored memories and pending memory migration. `SemanticMinimum` must be a finite double in `[-1, 1]`. Raising it makes semantic retrieval more selective; lowering it permits weaker semantic matches. At `1`, automatic situational recall is empty, including lexical and concept matches. Explicit search and reconciliation retain independent lexical discovery. Memory configuration is captured per operation and user turn when the repository is bound. Threadsmith does not watch configuration files for live reload: restart or reopen the repository after a file edit. A threshold-only change reranks cached retrieval for the next request while reusing query vectors; it does not rebuild note vectors or change `SpaceId`. Tool enable/deny controls withhold model operations and automatic memory injection together; explicit manual management remains available. Old `context:repositoryMemory` settings are ignored with a deprecation diagnostic.

Set `tools:config:memories:Recall:RerankerEnabled` to `true` to enable optional local cross-encoder reranking after mandatory semantic admission and hybrid ranking, before the final context cap. It is disabled by default. `RerankerCandidateLimit` defaults to 8 and accepts any positive count; a smaller pool can return fewer memories than the context maximum. A successful score uses a raw relevance logit: higher ranks first, with hybrid score and stable ID breaking ties. Raw logits are used only for ordering discovered candidates, including negative scores. Candidate and context limits bound selection. `standingPreferenceWarningThreshold` defaults to 3 and accepts nonnegative values. At startup, after a successful manual or model addition, or after an update explicitly selecting standingPreference, following any eviction, Threadsmith warns only when the standing-preference count is greater than that threshold: `You now have {n} preference memories. You may want to consider adding some of these to AGENTS.md for the repo.`

`reranking:cpuThreads` is a startup-only setting, default 8, any positive count. Restart to change it. The model is loaded lazily and reused; disabling ordinary reranking or having no recall candidates avoids conversational reranking inference; enabled reconciliation scores independently. Source users run `eng/Stage-RerankerAssets.ps1` to stage the pinned model and vocabulary; releases bundle them. Runtime performs no downloads. Missing assets, inference errors and invalid scores retain the original semantically admitted automatic selection and produce diagnostics; rejected candidates cannot return through fallback. The verified reranker accepts 512 tokens including one CLS and two SEP boundaries. Native batches contain at most eight pairs; larger configured comparison windows use the existing ordered batching path. Recall constructs one question of at most 128 tokenizer content tokens for all candidates: current instructions take priority; long instructions retain their opening and closing sentences, each capped at 64 tokens, and shorter instructions use remaining room for task context. Candidate memories are always complete. Original and used question counts expose reduction separately from incomplete pairs. Reconciliation compares both complete memories and never uses recall reduction. Pairs that still cannot fit are rejected before inference: recall falls back to hybrid ordering for the whole pass, while reconciliation refuses to add on incomplete comparisons. The embedding limit remains 256 tokens. Failed reranking is cached only within an identified user turn and retried later. Recall question extraction does not generate new text or alter stored memories. The existing character admission bound also applies; bounded recall instructions preserve both ends.

Included situational memories carry the caption **Repository memories that may be helpful**, followed by guidance to use them only when relevant. Standing preferences have a separate **Standing preferences** caption and guidance that they apply across requests. Both remain untrusted reference data. Standing preferences bypass the 2,000-token situational framing budget; all content and captions still count toward the model input capacity.

The bundled CPU encoder works locally and independently of the conversational model. If it is unavailable, writes that change text fail visibly and automatic situational recall returns no candidates with diagnostics. Explicit search and reconciliation retain their existing qualification and completeness rules. Type-only updates reuse the stored vector. A failed search index preserves readable standing preferences; if the memory database cannot be read, context assembly fails with an explicit error. Imported older manual notes remain inspectable even when too long for the encoder and can be corrected with `update`. See [conversation context operations](conversation-context.md) for migration backups and recovery.

## Inspection

`/context inspect` reports:

- effective mode and configuration/session source;
- current archived message identity;
- empty legacy automatic-summary fields, never restored as prompt content;
- included and omitted recent messages;
- selected, final included, and budget-excluded repository-memory IDs/content revisions;
- actual-submission receipt outcome and elapsed accounting time, separate from preview/assembly;
- source message, run, and evidence identifiers;
- lexical/semantic ranks, cosine/fusion scores, optional cross-encoder scores, query truncation, model space, cache reuse, rebuild/fallback rationale;
- category token accounting and exact pressure reductions;
- context-window pressure and the assembly pressure indication;
- the latest active-turn pre-sampling estimate, context/budget pressure reason, main-profile output allowance, configured/effective retention, candidate profile identity, combined summary-and-continuation admission, exhausted dimensions, eligible/compacted/retained group counts and tokens, summary/pruned/history generation, cut range, backoff, and classified outcome;
- the before/after complete-request token estimates and active-turn outcome. The shared headless inspection projection additionally carries exact-source candidate, removed, retained, and opaque counts; source characters reclaimed before receipt overhead; and whether projection avoided a summary.

Inspection contains metadata, bounded sanitized memory content only in the assembled prompt, and no secret/provider/tool payloads.

## Reconciliation and concept recall

Reconciliation applies to both manual and model adds and searches both standing preferences and situational notes. It is independently configurable from conversational recall, including when `Recall:MaximumResults` is zero. A sufficiently similar note returns a non-writing collision response with its stable ID, current revision and text. Choose an update of that ID or explicitly confirm that the proposed note is distinct. The model receives the same decision through the ordinary `memories` tool result.

```text
/memory remember --type situational --kind constraint --concepts cancellation Pass cancellation tokens through async boundaries.
/memory update <id> --expected-revision 1 --concepts cancellation,async Include async iterators in this convention.
/memory remember --confirm-distinct-from <id>@1 This is a separate convention.
/memory update <id> --concepts [] Keep the note but clear its concepts.
```

Use `--` before text beginning with option-like syntax. `kind` is `unspecified`, `constraint`, `decision`, `convention`, `requirement`, or `finding`; it describes content independently of memory type. Omitted/null metadata on update preserves the existing values, while an empty concept list clears them. Concepts normalize with Unicode NFKC, trimming, invariant lowercasing and ordinal deduplication. At most eight inputs are accepted, each up to 48 Unicode scalar values comprising letters/digits and single internal hyphens. Kind and concepts do not boost ranks or grant authority.

Superseding replaces the existing ID and advances its revision. A stale expected revision fails without overwriting newer content. A distinctness retry must acknowledge the current revisions of every returned collision; concurrent new/changed candidates trigger another decision. The transaction fences the searched repository revision and permits one search retry before reporting conflict. Failed, cancelled or incomplete required comparisons never permit a write or capacity eviction. Successful prefix-scored pairs are valid bounded comparisons, with `PairTruncated` retained; they do not truncate stored memory text or replace the caller's revision-specific reconciliation decision. Truncated embeddings or bounded search queries still cannot authorize a write. Exact text duplicates still return the existing ID. Collision output is bounded; omitted candidates are reported and cannot be silently acknowledged. Search uses an independent result bound: reconciliation does not inherit the conversational context cap or storage capacity. Structured search details report lexical, semantic, reranker and concept branch states (`Disabled`, `NotRequired`, `Completed`, `Unavailable`, `Incomplete`), discovered candidate counts, comparison-window omissions, result-limit omissions and pair truncation. Comparison-window omissions are separate from serialized-output omissions; the bounded check is not exhaustive duplicate detection. Manual collision feedback reports the comparison-window count, and model results carry the same search details.

The settings below are relative to `tools:config:memories`:

Each scenario has its own block under `tools:config:memories`. Automatic recall requires semantic admission; explicit search and reconciliation retain independent branch discovery:

| Setting within block | Recall default | Reconciliation default | Meaning |
|---|---|---|---|
| `SemanticMinimum` | `0.47` | `0.47` | Strict cosine minimum in `[-1,1]`: mandatory for automatic recall, a branch discovery threshold for explicit search/reconciliation. |
| `RerankerEnabled` | `false` | `true` | Order discovered candidates with complete cross-encoder scores. Required when reconciliation is enabled. |
| `RerankerCandidateLimit` | `8` | `20` | Positive hybrid comparison window. |
| `Concepts:Enabled` | `false` | `true` | Match tool hints or supplied memory concepts; cannot bypass automatic semantic admission. |
| `Concepts:CandidateLimit` | `4` | `4` | Reserved concept-only slots for explicit search/reconciliation; automatic recall admits no concept-only candidates. |
| `Fuzzy:Enabled` | `false` | `false` | Use spelling alternatives for both unmatched memory-text terms and unmatched concepts. |
| `Fuzzy:MaximumDistance` | `1` | `1` | Positive native spellfix weighted edit-cost bound. |
| `Lexical:MaximumExpansionsPerTerm` | `3` | `3` | One to three alternatives per unmatched text term of at least five characters. |
| `Lexical:MaximumExpansions` | `16` | `16` | Positive total additional text-term bound per query. |

`Recall:MaximumResults` defaults to 3; zero disables situational recall without suppressing standing preferences. `Recall:MaximumQueryCharacters` defaults to 8,000. `Reconciliation:Enabled` defaults to false; its returned candidate bound is the hybrid window plus enabled concept slots. Storage capacity, standing-preference warnings, memory text/list limits and shared query-term/cache/diagnostic bounds remain top-level because they apply across operations.

Weighted memory admission has been removed. The four routes use baseline hybrid retrieval and optional cross-encoder ordering; there is no scoring mode, weighted threshold, or normalization policy to configure. Remove any `Scoring` blocks from `Recall`, `Reconciliation`, `Intelligence:Recall`, and `Intelligence:Reconciliation`; they are rejected with retirement guidance. Existing semantic qualification, comparison/result limits, concept filtering, intelligence routing, and incomplete-search reconciliation safeguards remain in force. No memory or embedding migration is needed.

Configuration migration: move top-level recall search keys into `Recall`, rename `MaxRepoMemoriesInContext` to `Recall:MaximumResults`, and move `ConceptRecall` into `Recall:Concepts`. Rename reconciliation `CandidateLimit` to `RerankerCandidateLimit`. Copy former top-level lexical expansion limits into each scenario’s `Lexical` block, and replace separate text/concept fuzzy switches with one `Fuzzy` block per scenario. Retired paths are rejected with migration guidance rather than silently ignored. Repository overrides inherit only the corresponding scenario’s values; reopening another repository restores the fallback values.

Cross-encoder scores only order discovered candidates; they are not absolute relevance probabilities. Candidate and result limits bound output. Fuzzy distance defaults to 1 in native spellfix weighted edit-cost units, not unit-cost character edits. Evaluate ranking quality and fuzzy coverage with representative notes. Automatic recall always requires semantic admission, regardless of `Recall:RerankerEnabled`; concept-only candidates cannot qualify. Explicit search and reconciliation retain their complete-reranking requirement for concept-only candidates. Reconciliation uses `Reconciliation:RerankerEnabled`, default true; validation rejects false while reconciliation is enabled. `MaximumListBytes` defaults to 48 KiB and must be at least 24 KiB with reconciliation enabled. Restart or reopen the repository after editing these settings.

Explicit mixed-case code names such as `FindSymbolAsync` take priority before the lexical term cap and can qualify by an exact FTS token match without a second prose term. Case variants share one slot. This lexical evidence cannot independently admit an automatic recall candidate. It is case-insensitive lexical matching, not compiler symbol resolution; code-name hints do not use fuzzy expansion. Ordinary prose keeps its existing two-term qualification.

Context inspection preserves ordinary and intelligence search outcomes separately, with bounded per-memory stage evidence, model identity and complete-pair token counts. Semantic rejections distinguish `semantic threshold` (score at or below the minimum) from `semantic scoring unavailable` (missing, invalid, incompatible, or unavailable embeddings). These bounded per-memory outcomes contain no memory text or vectors and remain separate from comparison-window, result-limit, and final prompt-budget omissions. Ranking caches include the admission policy and threshold; cached explicit search results cannot bypass automatic admission. Detailed rows are omitted from model-facing memory-tool results so actionable reconciliation texts keep their output budget.

Native tool concepts are ephemeral applicability hints, not new memories. Hints are collected when either ordinary recall or effective intelligence recall enables concepts. Up to 64 distinct hints accumulate per active run, in deterministic order, and refresh memory before the next ordinary model continuation. Each refresh qualifies and ranks situational memories against current instructions and accumulated concepts. Earlier selections reserve no slots: newly relevant entries can displace them within the existing context cap; updated entries are re-evaluated and removed entries disappear. Steering changes relevance, and repository changes or a new run clear the state. Child loops keep independent state. Hints are not inferred from tool results, persisted in conversation archives, or used to request another model call.

When a provider continuation is bound to previously delivered history, memory refresh preserves that history and appends a current snapshot after completed tool results through the existing continuation path. The snapshot supersedes earlier memory context; an empty snapshot indicates that no memories are currently included. Updated or removed text in earlier delivered snapshots remains historical. Current inclusion metadata and receipt accounting follow the refreshed selection.

Exact concept lookup uses stored normalized metadata. Explicit search and reconciliation can discover concept-only candidates, unlike automatic recall; reconciliation uses concepts supplied with an add and compares full proposed text against existing memory text to rank candidates for caller review. Its concept slots supplement its hybrid candidate window, and the result bound covers both windows. Explicit updates still replace the identified revision without running a new add check.

Optional spellfix1 supports two separate vocabularies in one persistence-owned native connection: stored concepts and indexed memory-text terms. Lexical expansion uses the repository's FTS vocabulary in the same read transaction as content, revision and matches. It expands only unmatched terms of at least five characters, keeps original terms and exact BM25 results, and appends fuzzy-only matches after exact lexical matches. Alternatives count once per original query term, preserving the existing multi-term qualification rule. The original full text still supplies semantic inference and reranking. No repository files are scanned.

The native owner retains at most these two vocabularies, reusing them for the same repository/revision/vocabulary and replacing changed state. Cancellation or native failure discards derived state; owner disposal releases the connection. Context hint caches distinguish vocabulary scope. Degraded fuzzy results are retried rather than cached as success. Missing/invalid assets preserve exact conversational recall with visible degradation; an enabled reconciliation check with incomplete configured discovery cannot authorize a write. Structured inspection/tool results report separate exact and fuzzy lexical branch states and bounded expansion mappings, alongside concept outcomes and comparison/result omissions. No extra inspector or vector output is introduced.

Migration 12 defaults existing rows to unspecified kind and empty concepts, rebuilds text FTS membership for both types, and preserves IDs, types, text, vectors and usage. Since adding standing preferences changes BM25 corpus statistics, lexical ranks can change. Metadata-only updates preserve vector bytes and attach them to the new content revision. Removing a note cascades its concept rows. The repository-bound store forwards concept resolution through the same active binding.


## Active-turn tool continuation compaction

Every tool round adds calls and results to the active conversation. Without compaction, each later model request carries those results again. Repeated source reads can therefore make requests grow even when they add little new information. Threadsmith manages that growth in two stages: it first removes source text that is provably duplicated by newer active context, then uses a model-written summary only when deterministic removal does not resolve the pressure.

### Three representations with different purposes

| Representation | Purpose | Changed by source projection? |
|---|---|---:|
| Stored evidence and tool results | Audit, recovery, and durable execution records | No |
| Active chronological call/result groups | Dependency and lifecycle state for the current run | No |
| Prepared model request | The exact messages and schemas serialized for the next provider call | Yes |

Source projection is a request-time view. It does not delete or rewrite the original result. The model receives a smaller request, while the host retains the admitted sanitized evidence needed for bounded recovery.

### Request lifecycle

In model-facing edit feedback, findings with identical non-location fields can share their rule, message, file, project, producer, and origin. `AdditionalLocations` lists every further occurrence in order. The first location stays on the finding. This grouping applies within one report only; a narrower retry or partial report does not clear earlier findings. Typed edit results are unchanged.

For every ordinary multi-round evidence or planning request, Threadsmith:

1. Builds the complete provider request, including instructions, messages, tool schemas, and provider framing, while reserving the selected profile's required output capacity.
2. Estimates that exact prepared input with the canonical provider-wire estimator and checks it against the remaining input capacity and execution budget.
3. Below pressure, checks for new source evidence before considering a rewrite; unrelated tool rounds reuse the current history. When a scan produces no usable reduction, the next below-pressure scan waits for as many new groups as were retained at that scan. Duplicates can stay visible during that interval; pressure bypasses the wait.
4. Checks already delivered `read_file` and `code_explore` results for exact source ranges that a newer result fully covers.
5. Replaces eligible older source bodies with compact receipts and rebuilds the complete request, including the conditional recovery-tool schema.
6. Activates the projection only when the rebuilt request has positive net token savings and passes the pressure and capacity checks. If projection saves tokens but cannot resolve the pressure alone, the existing summary fallback evaluates a dependency-safe projected prefix.
7. Validates the final request immediately before dispatch. A receipt cannot survive without its supporting newer source and authorized evidence.

A newly completed tool group must first reach the model exactly in a later completed request before it can become eligible. Current user input, host and repository instructions, output contracts, canonical tool definitions, and the initially assembled prefix remain unchanged.

### Concrete example

Suppose one tool result contains `Parser.cs` lines 1–400 and a later result contains lines 1–500 from the same file snapshot. The ordinary history would resend both source bodies:

```text
read_file Parser.cs lines 1-400
[400 lines of source]

read_file Parser.cs lines 1-500
[500 lines of source]
```

Under pressure, the prepared request can instead contain:

```text
read_file Parser.cs lines 1-400
[receipt: exact source is covered by the later result; original evidence is recoverable]

read_file Parser.cs lines 1-500
[500 lines of source]
```

The model still sees the newer complete source range and the fact that the older call occurred. The repeated 400-line body is absent from the serialized request. With a chain such as A covered by B and B covered by C, older receipts point directly to the newest surviving result rather than forming a recovery chain.

### Exact proof and fail-closed behavior

Threadsmith removes an older range only when all applicable facts match:

- the older and newer results came from the same supported producer: `read_file` with `read_file`, or `code_explore` with `code_explore`;
- both identify the same normalized file path and raw-file SHA-256 snapshot;
- the newer range is equal to or wholly contains the older range;
- the exact sanitized lines previously delivered to the model match the recorded visible-range digest;
- `code_explore` results also have the same workspace generation; and
- the supporting newer source will remain model-visible in the final request.

Partial overlap, cross-tool overlap, changed or missing digests, different workspace generations, hidden-only sidecars, malformed metadata, unsupported producers, never-delivered results, and candidates outside the bounded 256-item assessment remain unchanged. Whole source fragments are removed; Threadsmith does not split a result to remove only its overlapping subsection.

### Recovery

When the final request contains receipts, Threadsmith dynamically advertises `read_active_turn_evidence`. The tool returns bounded pages from the original sanitized evidence. Current-run source authorization is tied to the same session, run, repository identity, evidence record, and producing tool invocation. Completed-turn receipts can also authorize retained historical check observations and diffs from the same session and repository through their immutable origin association; see [completed-turn receipts](conversation-loop.md#completed-turn-receipts). It uses the ordinary tool pipeline, so normal policy, events, cancellation, paging, and execution accounting apply.

Recovery never rereads the current repository file. A current reread could return different content and would not prove what the model originally saw. Missing, stale, or unauthorized evidence produces an explicit result. Summarizing a receipt-bearing raw group revokes its recovery reference, and final validation rejects any projection that would leave a receipt without its supporting source. A model-initiated recovery can add a tool round; projection itself adds no provider call.

### Token and transport efficiency

| Layer | Effect |
|---|---|
| Model input | Repeated source tokens are removed from the complete prepared request. The before/after estimate includes receipt text, the recovery schema, and message framing; admission separately preserves the selected profile's output reserve. Reported savings are therefore net input-request savings rather than raw text estimates. |
| Network transport | Removed source bodies are not serialized into the provider request. The request therefore carries fewer characters and normally fewer bytes as well as fewer tokens. This is omission at request construction, not compression applied after serialization. |
| Provider calls | Projection requires no model call. It can avoid a summary-provider call when exact removal resolves pressure. Recovery adds a normal tool round only if the model requests the omitted body. |
| Host storage | Original sanitized tool results and evidence remain stored under existing retention rules. The optimization reduces provider-bound context, not durable evidence size. |
| Provider caching and billing | Threadsmith advances `HistoryRewriteGeneration` so providers cannot reuse an incompatible opaque conversation identity. The unchanged prefix can still qualify for provider prefix caching, but cache accounting, billed tokens, latency, and byte encoding remain provider-specific. |

Small duplicate results can cost more to describe than they save because a receipt and recovery schema have fixed overhead. Threadsmith compares the complete before/after requests and keeps the raw result when net savings are zero or negative. Workloads dominated by unique reads, partial overlaps, or rapidly changing files should therefore show little or no source-projection benefit.

The deterministic high-overlap evaluation replaced 36,615 repeated source characters. The third request fell from an estimated 22,161 input tokens to 13,098, a 40.9% reduction; cumulative estimated input across three requests fell from 37,930 to 28,867, a 23.9% reduction. Model-request count stayed at three and no summary call was needed. These figures include receipt and recovery-schema overhead and demonstrate the mechanism under deliberate overlap; they are not a general workload or billing forecast. See the [Plan 113.2 evaluation](https://github.com/Threadsmith-NET/Threadsmith.NET/blob/main/docs/implementation-plans/evidence/plan-113.2-deduplication-evaluation.md) for the fixture, controls, and limits.

### Summary fallback and execution budgets

Execution budgets are opt-in for each cumulative dimension: tokens, calls, wall-clock time, and cost. Omitted values and zero disable that quota; positive configured values enforce it. Usage accounting continues when quotas are disabled. Budgets are scoped per run by production composition and by the default concrete `ExecutionBudget` path. This keeps concurrent runs from racing a shared admission snapshot. Callers that provide a custom budget factory own any intentional cross-run sharing. Within one run, ordinary and summary provider requests remain serial, and actual reported usage is accrued before the next admission check.

At 75% of the active main profile's effective input budget, after honoring that profile's effective request output reserve, the host may replace an older delivered prefix with one validated cumulative summary. The same path is assessed when the prepared ordinary request cannot fit the remaining execution budget. The configured 12,000-token newest-raw target stays independent of the pressure threshold, frozen request cost, and summary allowance. Retention rounds up to complete groups, or keeps all available groups when there is less history; at least the newest complete group remains exact. Actual input-capacity checks and emergency reduction remain separate. Activation requires positive estimated savings in the rebuilt request, but it does not require one compaction to fall below the pressure threshold. Ordinary candidate batches retain a 65,536-token host limit. If the first complete source group exceeds that limit, the host may summarize that group alone using the selected candidate profile's available capacity. The prepared request includes the prior summary, prompts, serialization overhead, and effective output reserve and must still fit that profile's context window. A group that cannot fit produces a `CapacityExceeded` inspection with its sequence, estimated input tokens, available capacity, and output reserve before any provider call; the original continuation remains active. Groups are not split. One global projection budget still applies across at most 48 source groups and 512 call/result messages. Candidate output is requested using 80% of the summary allowance by default: 13,107 output tokens for the default 16,384-token allowance, subject to the provider's supported controls. Completed rendered summaries have a separate 65,536-character host bound used to derive conservative continuation admission. Provider stream controls, normal-completion checks, and rebuilt-request savings and capacity checks remain separate. When no separate candidate profile is configured, the active main profile remains the fallback. Repository content cannot disable, delay, or lower the pressure boundary.

An optional repository-excluding trusted setting may route candidate calls to a different configured model profile or provider. Resolution and dispatch use a repository-excluding user/machine/host-owned catalog/provider snapshot, so repository-only profiles and repository overrides cannot add, rewrite, or reroute the selected auxiliary model. Candidate credentials require user-owned-or-higher secret authority; repository secret stores cannot satisfy or replace them. That profile owns candidate routing, context/reserve, hard output maximum, default reasoning, temperature, timeout, retry, sensitivity, and cost; it must support streaming `Summary` work. The active main profile still owns pressure, emergency capacity, and the rebuilt ordinary request. Candidate calls advertise no tools and receive a required-first bounded task objective/acceptance intent, the complete prior active-turn summary when present, the newly old selected raw tool activity, and host-observed file lists. The model returns one completed Markdown checkpoint. The host validates schema, exact cumulative covered group range, host file lists, sanitization, authority markers, and rendered size; strips any model-emitted `Files read` or `Files changed` sections; and appends host-owned cumulative file lists. Every unclassified tool-result group is conservatively repository-sensitive at the auxiliary boundary. Sensitive candidate input and request-specific cost-ceiling incompatibility are rejected during preflight when the configured candidate profile cannot receive them, before hooks or provider I/O. Before each actual attempt and retry, the host admits the prepared summary request together with a provider-prepared worst-case continuation for that attempt's exact prefix. The combined check includes input, output that can physically fit in the selected context window under the provider's enforced request ceiling or hard profile maximum, two calls, and reviewed cost. Unknown pricing remains unknown and cannot enforce a cost limit; provider timeouts are not treated as whole-operation duration bounds. Rejected attempts invoke neither hooks nor providers and accrue no call. Actual reported usage remains authoritative and is accrued once. The rebuilt ordinary request is checked again after summary usage accrues. Every dispatched candidate attempt crosses the managed model-request hook boundary and independently records reported-or-missing usage, call count, duration, and its true profile identity. Activated summaries are historical assistant evidence explicitly labeled as untrusted and non-authoritative; they never become durable conversation or repository memory automatically.

Interactive candidate execution temporarily projects `COMPACTING CONTEXT` with the estimated input tokens, pressure threshold, and elapsed time. Completion emits one content-free line with the closed outcome plus actual model-visible before/after/savings/profile/duration and then resumes ordinary `THINKING`. The shared started/completed events contain no summary, rationale, source, prompt, or tool-result content; headless consumers receive those structured facts without terminal text.

A successful replacement increments a provider-neutral history generation. Compiled providers receive the complete rebuilt stateless request and therefore do not reuse an opaque response/conversation identity from the prior generation; the unchanged frozen prefix and canonical tools still permit safe provider prefix-cache reuse. Ordinary conversational runs keep the bounded summary checkpoint in memory, while original sanitized tool events and evidence remain durable under existing retention policy.

Cancellation and failed validation leave the original continuation active. Provider failures or zero-or-negative-savings candidates enter a two-pressure-round backoff. An ordinary request that cannot fit and has no feasible summary-plus-continuation path fails with controlled budget exhaustion before provider dispatch. If the request still fits, the turn continues unchanged; if it does not fit context capacity, the deterministic compatibility reducer may shorten only older groups already delivered verbatim. A never-delivered group is not silently shortened and produces a controlled capacity failure when it cannot fit.

## Historical automatic memory and failure behavior

`/context compact` no longer promotes completed turns into structured facts. Historical automatic items/snapshots may remain readable as archive metadata but never feed current prompt restoration, including resume or clone. Ordinary conversation messages and model-generated active-turn compaction remain separate context sources.

Evidence storage sanitizes structured JSON value-by-value, preserving valid syntax and retaining original formatting when no redaction occurs. Non-JSON evidence retains ordinary text sanitization. Situational search failures omit situational matches while preserving readable standing preferences. If the underlying memory snapshot cannot be read, assembly fails explicitly because required preferences cannot be recovered; cancellation still cancels the request. Receipt-accounting failure is diagnosed without a second model submission.

## Configuration

Configure repository overrides under `context:conversation` in `.threadsmith/config.*`. The complete schema is in `.threadsmith/config.example`.

To select one active-turn compaction model for the main loop and all subagent roles, set the following only in machine configuration, user configuration (`~/.threadsmith/config.json`), or the trusted `THREADSMITH_` environment layer:

```json
{
  "context": {
    "activeTurnCompaction": {
      "profileId": "00000000-0000-0000-0000-000000000000",
      "reasoningLevel": "medium",
      "summaryBudgetTokens": 16384,
      "modelOutputBudgetPercent": 80
    }
  }
}
```

The GUID must identify one enabled profile in the repository-excluding immutable user/machine/host-owned provider catalog. The profile must support streaming and either declare `summary` in `intendedWorkloadClasses` or leave that list empty. Optional `reasoningLevel` defaults to the profile setting; an explicit value must be supported. Both main and child summaries use this model and reasoning, without changing their task models or pressure triggers. Repository `config.json` values at this path are ignored, and repository provider-catalog additions/overrides are excluded from candidate resolution, provider instructions, and dispatch. Remove or set both model fields to `null` to restore each loop's own active model and reasoning; a reasoning override without a profile fails startup. Trusted main-loop `summaryBudgetTokens` and `modelOutputBudgetPercent` can also be set at this path; subagent summary budgets remain under `agents:delegation:compaction:summary`. Changing these settings requires restart because provider catalogs and composition are immutable for the process lifetime.

Compiled defaults:

| Setting | Default |
|---|---:|
| `mode` | `ConversationAware` |
| `recentTurnTokens` | 32,768 |
| `recentTurnCount` | 12 |
| `recentTurnMaximumAge` | 7 days |
| `compactionPressurePercent` | 75 |
| `artifactThresholdCharacters` | 16,384 |
| `tools:config:memories:MaxNumberOfRepoMemories` | 20 |
| `tools:config:memories:Recall:MaximumResults` | 3 |
| `tools:config:memories:Recall:SemanticMinimum` | 0.47; finite `[-1, 1]`, with strict semantic score comparison |
| `tools:config:memories:Recall:RerankerEnabled` | `false` |
| `tools:config:memories:Recall:RerankerCandidateLimit` | 8; any positive count |
| `tools:config:memories:standingPreferenceWarningThreshold` | 3; nonnegative, warns when count is greater |
| `reranking:cpuThreads` | 8; startup-only, any positive count |
| `activeTurnCompaction.summaryBudgetTokens` | 16,384 trusted-only |
| `activeTurnCompaction.modelOutputBudgetPercent` | 80 trusted-only |

Invalid enum values, non-positive budgets, pressure outside 1–100%, malformed/missing/repository-only explicit compaction-profile IDs, statically incompatible profiles, runtime sensitive-data incompatibility, and request-specific cost incompatibility fail before model invocation. Active-turn pressure defaults remain host-owned; the optional candidate profile ID and summary budget partition are configurable only through trusted machine/user/environment configuration.

`context:conversation:compactionPressurePercent` controls the context assembler's recommendation for bounded cross-turn conversation history. It does not change the active-turn tool-continuation trigger described above. Exact source projection can run below the host-owned 75% trigger. Model-written summaries remain pressure-gated; `context:activeTurnCompaction` configures only the optional summary profile, reasoning, summary budget, and output partition.

## Retention and restoration

Persistence migration 2 owns archive, mode, memory, provenance-edge, and summary tables. Large sanitized bodies use the content-addressed artifact store and are hash-verified during restoration. Unknown future schemas and missing/corrupt artifacts produce bounded warnings rather than fabricated content.

`RetentionOptions.ConversationMessageBodyAge` defaults to 14 days independently of session-event retention, whose `SessionAge` default is also 14 days. `RetainConversationBodies` can preserve full bodies. Explicit repository memories follow their own capacity/eviction rules; retired automatic snapshots are never restored to prompts.

## Migration and backup recovery

The forward memory migration creates a SQLite-consistent, integrity-checked sibling backup before changing a file-backed database. Its name begins `threadsmith.db.pre-managed-memory-v10.` and ends `.backup`; the exact path is recorded in migration diagnostics/metadata. This uses SQLite's backup API and includes committed WAL contents; do not copy a live WAL database as a plain file.

Only active legacy entries with explicit manual/user-command provenance are imported. Their IDs, text, and timestamps are preserved where possible; usage starts at zero, capacity is enforced, automatic/inactive entries are excluded, and old repository-memory tables are retired. Oversized imported text stays inspectable and lexically searchable within context bounds; use `update` to make it encodable. Compatible vectors rebuild outside the migration transaction against unchanged content revisions.

For a deliberate rollback, stop every Threadsmith process using that repository. Preserve the newer database with a fresh SQLite backup first. Verify the recorded pre-migration backup with SQLite `PRAGMA integrity_check`, then restore it with SQLite's backup/restore API into the intended database while no application is connected. Keep the preserved newer database and its backup until verification completes. Restoring intentionally loses all changes since that backup; checking out older Git code alone never downgrades a database, and Threadsmith does not automatically overwrite a newer one.

## Verification

Automated acceptance coverage is in `Threadsmith.ConversationContext.Tests`, including explicit CRUD, complete-input bounds, lexical/semantic qualification, idempotent receipts, all three modes, legacy snapshot exclusion, restart restoration, prompt-injection escaping, pressure, cancellation/failure fallback, and TUI/headless command parity. Maintained terminal checks are in the source-repository [manual test plan](https://github.com/Threadsmith-NET/Threadsmith.NET/blob/main/docs/implementation-plans/manual-test-plan.md).

## Repository intelligence

Repository intelligence is an optional architectural memory category in the same repository-local store. It defaults off. `/intelligence onboard [depth]` looks for architectural choices and repeatable ways to make changes in today's code. A useful note names when to follow a pattern, the existing symbol or example to use, and any exception that changes the choice. Supporting files are attached separately. The normal model/tool run enables the collection on successful publication. Omitting `depth` supplies the full ancestry of a pinned current HEAD, including merged branches; a positive depth (for example, `/intelligence onboard 100`) selects up to the newest 100 commits before oldest-first processing. Onboarding delivers that scope through host-invoked `git_log` batches of commit messages and changed paths. The built-in `git_log`, `git_show`, and `git_diff` readers are temporarily available during onboarding and archeology runs even when disabled in ordinary tool settings. This does not modify saved configuration or other runs; trust, explicit tool denial, executable, and repository path restrictions still apply. It visits parents before children in chronological order, establishes provisional memories, reconciles later changes, and finishes by comparing guidance with current source and documentation throughout the repository. Messages and paths are discovery signals, not primary proof; `read_file` supplies current evidence and complete `git_show` file reads at full commit hashes supply historical evidence with revision receipts. Batches enter ordinary context compaction, tool policy, and activity reporting. Full-history onboarding rejects shallow clones. A bounded depth is allowed when the selected range stays above all shallow boundaries; otherwise fetch more history or choose a smaller depth. Repositories without Git or commits proceed with current-source collection. Repeating onboarding replaces only intelligence. Ordinary contextual notes and standing preferences retain their IDs, text, vectors, and separate storage capacity. Failed or cancelled collections preserve the previous committed collection. After each completed history batch, SQLite retains a separate resumable checkpoint containing prepared assertions, embeddings, supports, replacement selections, and bounded working notes. Repeating the same onboarding command resumes at the next batch when HEAD, requested depth, and published intelligence still match. A changed scope or published collection starts fresh with a diagnostic. Completed metadata is replayed locally to restore the cursor without repeating model investigation. Resumed source receipts are uncertain until re-read, and pending source coverage must be established again. Publication atomically removes the checkpoint; unfinished preparation never participates in normal recall.

Use `/intelligence refresh` to revisit pending source changes, or `/intelligence archeology <question>` for a read-only investigation of current code and relevant Git history. These operations use ordinary progress, tool policy, cancellation and completion. Collection can prepare intelligence changes through `memories`; it cannot edit source or ordinary memories. Only successful completion publishes prepared changes. Refresh clears only explicitly covered paths through the collection checkpoint; concurrent changes remain pending.

`/intelligence disable` stops the feature's monitoring and automatic refresh and removes intelligence from subsequent model requests and ordinary model `memories list` results. Stored assertions remain available through manual `/memory list` and `/memory inspect <id>`. `/intelligence enable` reactivates previously onboarded data but does not initiate onboarding. `/intelligence status` reports eligibility and any monitoring fault. Unexpected monitoring failure disables effective intelligence and emits a visible diagnostic; after correcting the cause, explicitly enable it to reconcile the observation gap and recover. Ordinary memories and semantic monitoring remain independent.

`/intelligence reset` opens an interactive selector asking `Are you sure?`, with No selected by default and Yes required to proceed. No or Escape leaves the collection unchanged. Confirmed reset cancels and joins collection/observation, disables intelligence, and transactionally removes the repository's intelligence assertions, their embeddings/concepts/supports/inclusion records, pending paths, unfinished onboarding checkpoints, and onboarding/fault state from SQLite. Ordinary memories, preferences, other repository identities, and session/event history remain. Retrieval sees an advanced memory-set revision. Run `/intelligence onboard` to create a new collection afterward; enabling alone cannot restore deleted intelligence. Headless reset directs the user to `--tui` for confirmation.

The background consumer shares file observation with semantic refresh and records added, modified, deleted and renamed paths, including files not yet cited by an assertion. Recall reads stored metadata without waiting for monitoring, scanning source, or invoking Git. Dirty supporting paths carry a changed-since-collection warning; gaps carry uncertainty. Both remain advisory and do not suppress eligible guidance. Current source takes precedence. Metadata changes invalidate cached selections and subsequent provider requests without re-embedding unchanged assertion text. Intelligence transitions rebuild provider context through the existing continuation path so stale eligibility and warnings are not retained in opaque replay.

The settings below are relative to `tools:config:memories`:

| Setting | Default | Meaning |
|---|---:|---|
| `Intelligence:Enabled` | `false` | Permit an explicitly onboarded, healthy collection. |
| `Intelligence:RefreshOnCommit` | `false` | Queue visible refresh when a new commit is observed. |
| `Intelligence:MaximumStoredMemories` | `20` | Separate positive intelligence capacity. |
| `Intelligence:Recall:MaximumResults` | `3` | Independent intelligence inclusion limit; zero disables its recall. |
| `Intelligence:Reconciliation:Enabled` | `true` | Require the shared collision check for intelligence adds. |
| `Intelligence:Reconciliation:MaximumResults` | `24` | Independent returned reconciliation candidate limit. |
| `ShowMemoryOutput` | `true` | Display actual memory additions to submitted context across all categories. |

`Intelligence:Recall` and `Intelligence:Reconciliation` use the existing `SemanticMinimum`, `RerankerEnabled`, `RerankerCandidateLimit`, `Concepts`, `Fuzzy`, and `Lexical` search settings. Intelligence recall enables reranking and concepts by default; explicit `Intelligence:Recall:RerankerEnabled: false` or `Intelligence:Recall:Concepts:Enabled: false` disables the respective feature. Collection writes 1–2 sentence implementation hints with short supporting code/documentation file lists and concepts through the shared memory metadata path. Recalled hints direct the model to inspect those files for relevant existing implementations. Concept recall still relies on supplied query concepts; this does not add request concept extraction. Intelligence reconciliation is also enabled by default and has its own result limit. Query, text, output and cache bounds remain shared. Reconciliation can surface ordinary notes as informational conflicts but cannot transfer their ownership or overwrite them from collection. Same-text assertions in different ownership partitions retain separate IDs and provenance; eviction and re-onboarding stay within their partition.

Commit automation uses validated standard reflog creation records and commit objects through the workspace Git adapter, without launching Git. It supports external commits and linked worktrees, coalesces duplicate notifications, and waits for normal frontend idle admission. Checkout, reset and reference maintenance do not request refresh. Clients that suppress reflogs or use custom messages may be missed; use manual refresh in those cases. Offline changes remain pending on the next open; no daemon runs while Threadsmith is closed. Commits arriving after a collection's captured generation remain eligible for another refresh.

Memory output groups actual included content under one Markdown heading per category, with blank-line-separated memory bullets and nested supporting-file lists. Intelligence uses the heading "Repository Intelligence that may be useful to guide exploration and/or implementation:"; situational memories and standing preferences use the same list format. Retrieval rationale and budget diagnostics are not repeated in the memory text. Supporting-path warnings remain visible through the shared Memory presentation role in interactive and headless runs. Terminal controls are encoded at the shared rendering boundary. The context viewer's Memories view remains available with `ShowMemoryOutput=false`, showing every memory included in the inspected request, including preferences and conversation-derived memory when present. Retrieval candidates and capacity omissions are not announced as injected memories.

### Onboarding coverage completion

Before choosing questions, onboarding reads the project layout, AGENTS.md where present, and relevant contributor and architecture docs for leads. A written rule suggests a question to investigate; only current implementation evidence supports saving the answer. Refresh applies the same distinction when a guide changes. It distinguishes tasks by what contributors actually do: importing an MCP tool and implementing a built-in tool need different guidance even if both reach the same dispatcher. Variants with the same authoring steps can share an answer. It traces a few existing examples through their integration boundaries to observable behavior, identifies shared facilities and repeated conventions, and checks another consumer before generalizing. The existing question field captures the scenario; conclusion captures the example, path, and facilities; supportingPaths retains verified source/documentation; gaps and followUpKeys retain unresolved boundaries; memoryIds links brief hints. Completion means accounting for the facilities needed to implement another such change, not merely inspecting one component in an area. This is model investigation guidance, not a new schema or automatic semantic-coverage validator. Investigation stops when implementation, a representative integration example, and relevant documentation support a scoped recipe. Another example is needed before claiming a convention. History supplies discovery signals; it does not require exhaustive subsystem tracing. Between batches, duplicate or obsolete questions are closed with evidence and links to canonical/current questions, and existing accepted memories are reused.

Checklist `priority` defaults to `required`, including for existing checkpoints. Missing major areas, unsupported retained advice, and material contradictions remain required. Deeper research unnecessary to apply supported guidance may be `optional`, with an explicit scope reason in `limitations`; its unanswered question, open status, and `gaps` remain visible. Token consumption, elapsed time, and capacity alone do not justify optional classification. An investigated item needs read evidence, a supported conclusion, and empty gaps. Follow-up keys must reference existing items. Checklists contain at most 64 questions.

After history, a focused final review first challenges each scenario's claimed completion against the boundaries promised in its original question. Existing conclusion fields retain a compact boundary-to-source account; unsupported boundaries reopen as specific gaps or linked required questions. The model investigates only those gaps and rechecks the affected evidence, without restarting verified scenarios. A handoff to an intermediary or a generic non-exhaustive-audit limitation does not establish downstream behavior promised by the question. The review also compares the answers back to those repository sources, not just to the original questions. A missed major contributor path becomes a new required question; unsupported generalizations and material contradictions must also be resolved or reported. Publication requires at least one required item and no open required questions or missing follow-up keys. Optional open questions do not block publication and produce visible completion diagnostics; concrete blocked questions also produce diagnostics. The host enforces structured state, while judging usefulness, priority, and semantic coverage remains the model's responsibility. There is no assertion quota or claim of exhaustive architecture coverage.

Version 2 onboarding checkpoints preserve final-pass preparation after completed model rounds, including empty-history repositories. Provider failures or round limits preserve the last completed checkpoint and the prior published collection. Resume validates history scope through the existing history tool, reopens investigated questions for source verification, and continues final coverage rather than repeating historical investigation. Version 1 history checkpoints remain readable. Changing history scope or the published intelligence baseline still restarts collection.

Onboarding now establishes its repository-derived initial coverage survey atomically with `memories initializeCoverage(survey)`. It validates the complete array before recording any item; a rejection requires resubmission of the entire survey. The host supplies the first pinned history page for startup/resume validation, but further history advancement and publication wait for survey initialization. Original area keys, names, questions and priorities survive checkpoints and cannot be replaced or downgraded; new discoveries use `updateCoverage`. Final review compares those original areas with their dispositions. An evidence-backed `outOfScope` result requires a conclusion and explicit scope reason. Both investigated and out-of-scope dispositions reopen for verification on resume.

Collection reconciliation retains explicit candidate ID/revision confirmations for the same normalized text, type, kind, concepts and sensitivity. Fresh source receipts do not change proposal identity; changed candidate revisions still require review. Ordinary immediate memory operations retain their existing stateless confirmation contract. Unfinished onboarding proposals are checkpointed separately from assertions and block publication. Resume retains their text/classification/concepts but requires fresh confirmations. `coverage(proposalKey[,proposalOffset])` provides bounded full-text inspection through `NextTextOffset`. An accepted write resolves matching proposal text. Alternatively, investigated coverage may explicitly resolve listed keys using `resolvedProposalKeys`, accompanied by accepted `memoryIds` or a supported `noMemoryReason`. The final gate rechecks linked IDs against accepted, surviving preparation after reconciliation or eviction. These coverage/publication gates apply to onboarding; refresh does not acquire a checklist.
