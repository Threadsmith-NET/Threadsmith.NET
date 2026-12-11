# Agent package authoring

An agent package supplies a persona and tool requirements for one ordinary delegated assignment. It is not a skill, plugin, executable, or new scheduler. Users can add roles without editing or rebuilding host C#. Use a [skill](skill-authoring.md) for a reusable procedure; an eligible agent can invoke one inside its existing child run.

## Locations and identity

| Scope | Package location |
|---|---|
| Application | `<installation>/agents/<package>/agent.json` |
| User | `~/.threadsmith/agents/<package>/agent.json` |
| Repository | `<repository>/.threadsmith/agents/<package>/agent.json` |

Each package directory contains its manifest and declared assets. Discovery reads bounded metadata; verification reads and hashes the assets. Opening `/agents manage` refreshes discovery. Repository packages can be shared in Git: this repository's ignore rules explicitly include `.threadsmith/agents/**` while keeping other local state ignored. Do not commit user policy or secrets. If another repository ignores all of `.threadsmith`, add narrow exceptions for the agents directory and its contents rather than exposing the whole state directory.

`agentId.value` is the exact, case-sensitive selector used in `delegate_agents.agents[].role`. IDs start with an ASCII letter or digit and otherwise contain only ASCII letters, digits, `.`, `_`, or `-`. The seven shipped IDs are reserved: `explorer`, `implementer`, `securityReviewer`, `testReviewer`, `performanceReviewer`, `architectureReviewer`, and `bugReviewer`. User/repository packages cannot replace them, even if the shipped package is absent or invalid. Duplicate custom IDs across roots are conflicts, not search-order overrides.

Command words such as `manage`, `verify`, `enable`, and `disable` are valid custom IDs. For an ID named `manage`, use `/agents verify manage` and `/agents enable manage`; bare `/agents manage` opens the package dialog. Package IDs do not identify running assignments. Live-run inspection and cancellation use delegation and assignment GUIDs.

## Minimal package

Create `persona.md` with exactly this UTF-8 text, **no BOM and one LF newline at the end** (48 bytes):

```text
Review code for clarity. Cite source locations.
```

Create `agent.json` alongside it:

```json
{
  "schemaVersion": 1,
  "agentId": { "value": "clarityReviewer" },
  "packageId": "example.agent.clarity",
  "version": "1.0.0",
  "displayName": "Clarity reviewer",
  "description": "Review code clarity with source references.",
  "publisher": "Example",
  "license": "Apache-2.0",
  "assets": [
    {
      "path": "persona.md",
      "bytes": 48,
      "sha256": "8b3308358e463ca6dfbe71b0cf8b3116a6e83a9b54fba7986046503b04b5c30d",
      "required": true,
      "kind": "instructions"
    }
  ],
  "requirements": {
    "requiredTools": [],
    "optionalTools": [],
    "inheritAvailableTools": true,
    "minimumHostVersion": "1.0.0",
    "maximumHostVersion": "1.999.999",
    "model": {
      "requiresToolCalls": true,
      "requiresStructuredOutput": false
    }
  },
  "workflow": {
    "workflowId": "assignment",
    "steps": [
      {
        "stepId": "assignment",
        "kind": "invokeProcedure",
        "instructionAsset": "persona.md"
      }
    ]
  }
}
```

The `workflow` shape reuses native package metadata but does **not** execute a skill workflow. An agent requires exactly one `invokeProcedure` step, one iteration, and a required nonempty instruction asset. Dependencies, host actions, prompt-file indirection, input/output schemas, and success/response-envelope fields are rejected. Only `instructions` and `reference` assets are accepted; undeclared files, escaping paths, links, bad lengths/hashes, duplicate JSON properties, and unknown fields fail verification. Reference assets are integrity inputs, not automatically injected persona text. The final child reply has no agent-specific response schema.

Changing line endings, adding a BOM, or editing text changes the byte count/hash. Recompute both from the actual file bytes; do not hash a re-encoded or trimmed string. The package digest includes identity, asset declarations, and tool requirements. An optional detached signature is verified under host trust policy, but is not itself part of that canonical digest.

## Verify, approve, and select

1. Put the package in the user or repository location above.
2. Open `/agents manage`. Select the package, use **F3 → Verify**, and inspect **F2** details (source, path, version, digest, and reason).
3. Press **Space** to enable it. Verification alone does not approve a new custom package.
4. Ask the parent model to delegate to `clarityReviewer`, or have it use:

   ```json
   {
     "agents": [
       {
         "role": "clarityReviewer",
         "task": "Review naming in the assigned component.",
         "context": "Cite source locations; do not change files.",
         "toolAccess": "readOnly"
       }
     ]
   }
   ```

Equivalent text commands are `/agents verify clarityReviewer`, `/agents enable clarityReviewer`, and `/agents disable clarityReviewer`. The modal uses those same host command handlers. A changed row is locked until the dialog is reopened. Group actions apply only to visible eligible members and report partial failures; completed decisions are retained when a batch is cancelled.

Approvals are persisted outside the repository in the versioned user store `~/.threadsmith/agent-policy.json` (`schemaVersion: 1`). It records exact package allowlist entries and enabled/disabled selectors, using the existing atomic policy persistence mechanism. It is separate from skill policy, skill verification records, workflow checkpoints, and agent execution checkpoints. Manage it through host commands rather than copying policy between repositories or editing it as a package asset.

A changed persona with an updated declared hash is a **new digest** and needs fresh explicit enablement, including for a trusted-signed custom package. Verification cannot silently carry approval across the change. Launch and execution boundaries recheck the frozen package; queued work cannot swap in replacement persona bytes. Invalid, denied, revoked, disabled, or conflicting packages cannot launch. Review trust details before enabling untrusted content.

## Tools and models

Requirements can narrow the caller's authority, never expand it. `inheritAvailableTools` includes only eligible caller tools; required native helpers may be resolved invocation-locally under the existing native-helper rules. Missing, denied, incompatible, consent-gated, or changed required registrations fail admission. Optional tools are used only when otherwise eligible, not automatically enabled.

The privileged tools `write_file`, `edit_source`, and `run_process` must each be explicitly named in `requiredTools` or `optionalTools`, be present in the caller's exact tool snapshot, and pass ordinary trust, approval, path, and command policy. The minimal example declares none. The five shipped reviewers declare `write_file` for artifacts and `run_process` for Git inspection as optional. TestReviewer also uses `run_process` to discover and run tests. Implementer also declares `edit_source`, `write_file`, and `run_process` as optional. Explorer declares only `run_process` as optional for non-mutating investigation under the parent's permissions; use `toolAccess:"inherit"` when needed, otherwise `toolAccess:"readOnly"`. It must not edit or write files. `readOnly` excludes writes and process execution regardless of package declarations. Source edits retain exact-diff review, assignment mutation scope, and the shared transaction owner. Process authorization is not an OS sandbox.

Eligible native and Claude skills run inside the same child identity, slot, budget, evidence scope, and cancellation lifetime. Their steps cannot recover denied tools or parent-only authority. `delegate_agents`, `pr_fetch`, and parent-only consent remain unavailable to children; a skill requiring them is refused before running. See [skill operations](operations/skills.md) and the [delegation architecture](architecture/delegate-agents-tool.md).

Shipped IDs retain their host role/model mappings. Custom IDs use the existing Explorer host classification and routing; a package cannot select arbitrary providers, model profiles, roots, trust, budgets, or approval policy. Results preserve the exact `agentId` separately from the legacy `role` classification. See [parallel-agent operations](operations/parallel-agents.md) for scheduling, result identity, and run cancellation.

Package host-version bounds and model requirements are checked against the host-selected route before scheduling. An incompatible package is refused without switching models. Tool contract constraints require three-component versions such as `1.0.0`; built-in tool versions such as `1.0` compare as `1.0.0`. Unknown workload declarations and malformed version constraints are rejected during package validation.
