# Subagent inspection access

**Status:** Complete
**Delivery track:** Maintenance
**Prerequisites:** Existing delegation policy and ordinary tool pipeline.

## 1 Objective

Restore parent-equivalent inspection access for subagents, including configured external read folders.

## 2 Architectural Context

Use `AgentToolPolicy.Scope`, `ScriptFilePolicy`, and the ordinary policy engine. See [delegation architecture](../architecture/delegate-agents-tool.md).

## 3 Scope

Inherit approved repository roots and external read grants; preserve repository-relative remapping for worktrees.

## 4 Non-Scope

Changes to explicit read-only tool selection, mutation assignment ownership, parent prohibitions, or security-policy generation checks.

## 5 Current State

Assignment roots narrowed both discovery roots and external read grants, blocking authorized reference reads.

## 6 Proposed Design

Separate inherited inspection roots from assignment-scoped mutation roots in the existing policy derivation.

## 7 Public Contracts

No schema changes. Child inspection retains the parent's path permissions for each available tool.

## 8 Project/File Changes

`AgentToolPolicy.cs`, `ParallelAgentTests.cs`, and parallel-agent operations documentation.

## 9 Ordered Tasks

1. Separate read and mutation root derivation.
2. Verify repository discovery, external reads/listings, and retained denials.
3. Document parent-equivalent inspection behavior.

## 10 Testing

Verification: 19 focused `ParallelAgentTests` passed, followed by all 295 tests in `Threadsmith.ParallelAgents.Tests`. Existing mutation and policy-generation regressions passed. Manual cross-repository verification is documented in MTP-167 and was not executed against a live provider.

## 11 Security/Permissions

No access beyond parent grants. Parent exclusions, explicit tool restrictions, trust and approval checks remain enforced.

## 12 Observability

Use existing child tool events and authorization errors.

## 13 Migration/Compatibility

No configuration migration. Restart with the updated build to obtain corrected child contexts.

## 14 Acceptance Criteria

A child can inspect parent-authorized repository locations beyond assignment targets and read/list externally granted folders. Ungranted locations and prohibited paths remain denied; mutation scope remains bounded.

## 15 Risks

Accidentally widening mutation authority or failing to remap repository-local grants into an isolated worktree.

## 16 Documentation

Maintain [parallel-agent operations](../operations/parallel-agents.md) and the owning delegation acceptance/manual scenarios.

## 17 Open Decisions

None.
