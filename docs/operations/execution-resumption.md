# Execution recovery

Direct source edits persist host-owned effect identities and exact original/final endpoint hashes through the existing execution checkpoint store and artifact publisher. Intent is durable before the writer starts; the proven disk outcome is retained after the write, including cancellation and failure paths.

Repeated invocation of the same effect with the same owning session, run, repository and request returns its recorded receipt. A different request cannot reuse that identity. Recovery compares current endpoints with the recorded snapshot rather than replaying the entire write:

- Exact final bytes establish an applied effect.
- Exact original bytes establish a non-applied effect.
- A newly recorded forward direct edit may complete missing approved creations when at least one changed endpoint is already final, every other endpoint is final, and each remaining destination is still absent. The durable intent retains only the approved creations' exact encoded bytes, lengths, and hashes; all content is checked before publication. Empty files, encoding marks, and line endings are preserved.
- Other mixed states, unexpected bytes, unreadable endpoints, missing or corrupt evidence, and denied current authority remain blocked with a recovery reason. Legacy intents without creation content remain inspection-only; bytes are never reconstructed from previews.

Missing-creation completion uses the existing repository edit lease, journal, and confined atomic writer. Current mutation trust, scope, path protections, and policy generation are rechecked before either creation completion or all-final baseline/semantic publication. The complete effect is validated once at admission; each creation's publication rechecks live authority and that destination, followed by verification of every final endpoint. Cancellation permits non-cancellable disk inspection and durable outcome recording, not additional recovery writes; an already-final effect can still be recorded as applied, while a mixed effect remains unresolved until a later admitted invocation with a live token. Publication cannot overwrite a destination that appears after inspection. Already-final files are not rewritten, and a later failure does not roll back files already recovered. Replacement, deletion, move, and rollback replay are not supported.

All final endpoints are verified and refreshed through the transactional baseline and semantic workspace owners before dependent editing proceeds. Only then is `Applied` recorded under the original effect ID. If recording or refresh fails, intent remains unresolved; another attempt can inspect the resulting all-final state without rewriting files. A different requesting edit then follows normal materialization and exact authorization, while a retry of the original effect returns its recorded outcome. Recovery activity and receipts describe disk effects, not successful compiler, analyzer, build, or test validation. Creation payloads are durable host state, not ordinary receipt, activity, log, or model output. They are atomically persisted separately from effect metadata and loaded only when a mixed effect needs recovery. Pending metadata is read in bounded pages without holding a database reader during reconciliation. Required recovery freshness uses caller cancellation and the semantic owner's lifecycle bounds, never the optional immediate-feedback observation allowance.

Required snapshots and original-file artifacts survive retention while an effect is unresolved or its run outcome is unfinished. Cumulative diffs are published only when the effect history and current source identities establish that the changes belong to the run. External changes are preserved and reported rather than silently attributed to the model.

The latest retained committed edit can be rolled back through the same journal and transactional workspace. Rollback rechecks current identities immediately before destructive operations and refuses to overwrite newer changes.

## Historical sessions

Supported historical checkpoint schemas remain readable. Their plan, phase and event identities are compatibility data only. Reopening a historical session does not restore an executable planning workflow, approve changes, continue remaining steps or replay committed writes. Continue the objective through an ordinary conversation against current source.

Unresolved legacy write effects cannot safely be reconstructed from plan checkpoints alone. They cause a visible recovery warning and fence source editing until their state is explicitly resolved. Unknown or unreadable pending state fails closed. Compiler objects are reopened from the workspace; they are never restored from durable state.
