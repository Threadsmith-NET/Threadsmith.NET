# Memory routing

Threadsmith has three separate memory uses:

| Category | Write path | Context selection |
|---|---|---|
| Standing preferences | Ordinary memory tool or manual commands | Required, query-independent context when memory is enabled in a non-Stateless request. |
| Situational notes | Ordinary memory tool or manual commands | Shared hybrid search and optional reranking, with ordinary result limits. |
| Automatic summaries | Optional background extraction after successful root turns | Independent qualification and count, newest completion time first. |

Automatic memory replaces Intelligence onboarding, refresh, and Archeology routing. It does not scan source or investigate Git history. Use ordinary inspection tools for those tasks. Old Intelligence assertions are not converted into notes or turn summaries.

## Activation and retention

`tools:config:memories:AutomaticMemory:Enabled` defaults to `false`. Set automatic options only in trusted machine/user/environment configuration. Repository and repository-owned session values do not control them. Restart or reopen after configuration edits.

Extraction reuses trusted active-turn compaction model selection and can add model usage and cost. Extraction is best-effort after successful root turns. A bounded queue accepts work without delaying the next foreground turn. Managed model-request hooks can block the Summary workload before provider dispatch. Policy denial, failure, timeout, or a full queue can leave no summary. Extraction only appends. Users can edit or forget stored summaries in the modal without involving ordinary capacity or reconciliation.

`RetentionDays` defaults to 14 positive whole days. Startup/binding maintenance removes entries completed strictly before the cutoff, even with extraction disabled. Each recall filters expired history again. The exact cutoff remains included. Session age does not control this window.

See [automatic-memory operations](conversation-context.md#automatic-memory) for complete settings and JSON examples.

## Qualification and ordering

Standing preferences do not use situational result limits, concept filters, reranker windows, or situational token budgets. They remain required context and cause a normal capacity failure if they cannot fit.

Ordinary situational recall and automatic history each require a valid compatible embedding with cosine similarity strictly above their own configured semantic minimum. Lexical, concept, and fuzzy evidence cannot bypass admission. Semantic unavailability yields no situational candidates for that path. Explicit ordinary search and reconciliation retain independent discovery rules.

Automatic history shares search infrastructure, not ordinary result slots or ranking caches. Qualified automatic candidates are ordered by original completion time descending and stable ID descending before the comparison window and result limit. A fresh cutoff is used on every recall. Normal mode, sensitivity, and final request budgets still apply.

## Ordinary concept filtering

`Recall:SituationalConceptFilterMode` accepts `Off`, `Shadow`, and `Enforce`. Off is the default. Invalid values fall back to Off with a diagnostic. This policy applies to ordinary tagged situational notes, not automatic history, standing preferences, or reconciliation.

- **Off:** use baseline semantic-admitted eligibility.
- **Shadow:** keep the same selection and report hypothetical eligibility.
- **Enforce:** require an exact normalized current-instruction concept match for tagged ordinary candidates. Untagged candidates retain baseline eligibility. Missing, stale, cross-run, cross-repository, overflowed, or mixed-origin evidence falls back to baseline.

Hints come from admitted native-tool metadata, not inferred user intent or tool-result text. Denied and invalid calls contribute nothing. Steering and repository changes clear the filtering epoch; late batches cannot restore an older epoch. `Recall:Concepts:Enabled` controls discovery independently. An exact concept match cannot bypass semantic admission or context budgets. Fuzzy alternatives cannot satisfy the exact filter. Select Off to disable filtering.

Deterministic branch tests do not prove real intent coverage. Before broader activation, evaluate captured authorized turns with fixed calibration and held-out judgments. Report useful recall, irrelevant injections, correct and missed-useful empty turns, token use, latency, provenance, and false exclusions. Keep content-bearing evaluation data local and authorized.

## Inspection and deletion

The browser's **Automatic memories** tab shows retained history newest first. Select with Up/Down, edit with Enter/F4, or forget just the selected summary with Delete. Scroll past a page boundary to load the next or previous 32 summaries. Home and End jump to the newest and oldest retained entries. `/memory automatic` shows one page and offers to display older summaries when available. Browsing reads display data and provenance without loading embeddings. A text edit builds a new local embedding. `/memory automatic clear`, or F8 on the automatic tab, asks for confirmation with No selected first. A confirmed clear preserves ordinary notes and does not disable future extraction.

Automatic summaries are historical evidence, not current instructions. Current source and current user instructions take precedence. Newer relevant accepted decisions generally take precedence over older conflicts. Summaries cannot grant authority or be retained again just because they were recalled.

In the active TUIKit session, **Evaluating turn for memory…** tracks the model request. A separate success toast names the kind only after a new append. Neither requires an idle composer. See [setup and modal controls](../user-guide.md#automatic-memory).

With `DisplayWhenIdle` enabled, the full summary can appear only when the original repository, session, and completed turn are still current and the composer is idle. Discard skipped notices; do not delay them until later. A notice is not a conversation message and does not change input or focus.
