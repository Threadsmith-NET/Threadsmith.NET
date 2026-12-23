# Context Policy

Threadsmith.NET assembles each model request from explicit state and bounded conversation continuity. The model-context order is request-owned provider instructions when present, stable host policy, the applicable repository instruction/append bundle, canonical native tool definitions, stable conversation instructions, additional prefix instructions, recent complete exchanges, included repository memories/preferences, governed task/state/evidence/output requirements, current user input, and admitted continuation messages. Native tool definitions and provider instruction/schema fields remain separate request fields where the transport supports them, but their JSON property positions do not define model-context order. See [ADR-41](adr-41-canonical-cache-optimized-model-requests.md) and [request-order operations](../operations/cache-optimized-context.md#request-order). `/context map` reports final prepared request accounting in that host-owned order, while `/context inspect` retains assembly and reduction diagnostics.

## Ordinary conversation evidence

Repository maps, source excerpts, semantic facts, tool results, user constraints, accepted decisions, diagnostics and failures are eligible through the shared evidence policy. No planning-phase or approved-plan gate controls evidence admission.

Within an eligible set, accepted decisions are selected first, then relevance, recency, and stable evidence id. Stale items are excluded. Duplicate content keeps its strongest item. Provisional evidence admission is bounded by the largest configured profile input capacity so a legacy global ceiling cannot discard evidence before model selection. Threadsmith then resolves the request's selected model once and reduces the final request to that profile's configured context window minus its configured maximum output-token reserve. Evidence that would exceed this per-model budget is omitted rather than truncated. The context inspector records every decision, token estimate, selected-model window, output reserve, and effective input budget. There is no shared `context:maxTokensPerRequest` cap across models.

Invalidations are queued when repository or semantic state changes, after applied mutations (including both move paths), and after rollback, then applied before the next assembly. File dependencies retain normalized paths, ranges, invocation provenance, and available SHA256 identities; all declared dependencies participate in invalidation. Change timestamps protect later reads from delayed event delivery. Admission indexes non-stale dependencies by session and path, superseding older differing file versions while preserving complementary ranges of the same version. Historical evidence remains inspectable. Source dependency metadata does not require membership in a mutation baseline and does not grant write authority. Project append files are re-read and content-hashed at the same boundary.

Model resolution uses the requested workload, required capabilities, sensitivity, cost constraints, and configured profiles. Advisory hints are snapshotted at the boundary. Invalid or incompatible hints are ignored with a recorded reason; an explicit user/session default takes precedence.

Ordinary conversation context uses stable host instructions, advertised capabilities and bounded evidence. Source-edit receipts and advisory diagnostics enter through normal tool results and provider-compatible continuations. Evidence provenance, freshness, replay and capacity checks remain enforced.

## Delegated child context

Plan-38 children receive a separate bounded `AgentContextSnapshot`: frozen objective/tasks/output contract, immutable parent baseline identity, role-eligible governed evidence, and the intersection of parent/assignment tools. Parent/sibling transcripts, hidden reasoning, unrelated conversation memory, and mutable sibling outputs are excluded. Dependency output can enter only after a durable join as schema-valid evidence. Explorer findings must cite evidence already admitted by the parent; accepted projections add child-run, assignment, model-profile, baseline, location, confidence, and invalidation provenance before later parent assembly.

## Skill procedure context

Plan-39 catalog discovery contributes metadata only. After explicit immutable selection, verification, enablement, compatibility, and schema validation, the skill loader reads only the current workflow step's declared instruction/schema/reference assets. Every segment is path-confined, hash-rechecked, strict-UTF-8 decoded, sanitized, token-counted, and tagged with scope/id/version/digest, step, asset path/hash, and required/optional status. Required content pressure fails; optional references omit deterministically. Skill segments remain untrusted procedure data below stable host policy, repository rules, trust, tool and host contracts, and governed evidence. Parent/sibling transcripts, hidden reasoning, unrelated skill bodies, signer keys, and raw provider/tool payloads are excluded.

## Automatic-memory context

Automatic memory is separate historical evidence from completed user turns. It defaults off and uses trusted settings. It does not have standing-preference authority. Ordinary memories retain their existing editing, reconciliation, capacity, and inclusion accounting.

Use a fresh retention cutoff on every automatic recall. Share query embeddings and hybrid search, but use independent result limits and no ordinary ranking-cache reuse. Compatible semantic similarity must be strictly above the automatic threshold. Order qualified summaries newest first before the bounded comparison window and final result limit. Normal mode, sensitivity, and complete-request token budgets still apply.

Render automatic history in a separate escaped `automatic_turn_memories` block with completion timestamp, kind, and source turn identity. Current user instructions and current source take precedence. Newer relevant accepted decisions generally take precedence over older conflicts. Historical summaries cannot grant permissions and must not be retained again merely because they appear in context.

Automatic history participates in context token accounting and inspection, but not ordinary-memory inclusion receipts. An idle append notice is presentation only; it is not a conversation message or input to later extraction. No source monitor, onboarding, refresh, or Git-history collection is required. See [ADR-59's automatic-memory amendment](adr-59-model-managed-repository-memories.md#automatic-memory-amendment).
