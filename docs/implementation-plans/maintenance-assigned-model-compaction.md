# Assigned models and child compaction

**Status:** Complete
**Delivery track:** Maintenance
**Prerequisites:** Existing model selection, child history, shared active-turn compactor and provider catalog.

## 1 Objective

Keep assigned models binding and compact inherited child evidence before first dispatch.

## 2 Architectural Context

Extend the existing selection policy and shared compaction cut selector. Reuse ordinary child request preparation, summary validation, archive/index and cancellation paths.

## 3 Scope

Reject automatic replacement of assigned profiles, including invalid saved selections. Admit initial inherited evidence to compaction using existing pressure settings.

## 4 Non-Scope

Changing initial selection when no model is assigned, explicit user model switches, or same-model transient retries.

## 5 Current State

Oversized child contexts previously selected compatible alternative models. Initial parent evidence was not eligible until after child delivery.

## 6 Proposed Design

Filter child selection to the assigned profile, reject incompatible explicit preferences in the shared selector, and remove the child retry-across-models loop. Permit the initial inherited-evidence group to use the shared compactor before delivery without retaining it as recent child activity.

## 7 Public Contracts

No new configuration keys. Assigned routes stop on unavailability or incompatibility. Historical routing provenance remains readable.

## 8 Project/File Changes

Models selection, startup selection, child model loop/history, shared compaction cut selector, associated tests, and model/delegation operations documentation.

## 9 Ordered Tasks

1. Remove the retired DeepSeek profile from the user provider catalog.
2. Disable automatic model replacement and retain actionable errors.
3. Enable initial child evidence compaction through the existing engine.
4. Run model, delegation, context and architecture regressions.

## 10 Testing

Regression coverage includes explicit missing/incompatible model rejection, no alternative dispatch, and initial evidence compaction before the first child request. Verification passed: parallel-agent suite 296; model-tooling suite 800 with two platform skips; context-caching suite 62 with six platform skips; architecture suite 500 with two platform skips. A subsequent focused model-selection run passed all 21 cases, including two new explicit-model rejection cases. Live provider verification was not performed.

## 11 Security/Permissions

Preserve assigned provider authority, sensitivity, tool policy and evidence lookup restrictions. Compaction failures retain original history and cannot authorize another model.

## 12 Observability

Use existing compaction and child failure events. Errors explicitly identify disabled failover and assigned-model incompatibility.

## 13 Migration/Compatibility

Restart updated instances to compose the changed immutable provider catalog. Invalid saved models now require correction instead of automatic replacement.

## 14 Acceptance Criteria

Scenario L: a child compacts initial context under pressure while retaining its assigned model. An unavailable or still-incompatible model stops without alternative provider/model calls.

## 15 Risks

A single irreducible evidence group can exceed even the configured summary modelâ€™s capacity; that remains an explicit failure, not model failover.

## 16 Documentation

Update model-provider and parallel-agent operations, Scenario L and MTP-167. Do not modify completed milestone contracts.

## 17 Open Decisions

None.
