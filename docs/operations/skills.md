# Governed skills and reusable workflows

The maintained `review` skill supports `mode: "pullRequest"`, `url`, and an optional configured `provider` ID. The host selects the account using configured URL patterns; the model asks for an account only when the tool reports ambiguity. Natural-language invocation and `/skills use` follow the same procedure and five reviewer roles. PR mode uses one `kind:"diff"` call in the lead review to capture inventory and diff, then supplies the completed snapshot ID to specialists for bounded reads. Ordinary changed-file requests use `kind:"inventory"`. See [provider setup, cache and refresh](pr-fetch.md) and [review examples](../code-review.md#review-a-pull-request). PR mode requires the enabled parent-only `pr_fetch` tool and its ordinary network/Secrets permissions; it does not fall back to branch comparison.

Threadsmith skills are host-owned declarative procedure packages. Skills are untrusted package content, not executable plugins, autonomous agents, or direct tools. Native packages may include inert C# script assets used only through the ordinary `csharp_script` tool. They can request only closed host actions, and every tool, plan, mutation, delegation, approval, transaction, validation, cancellation, and completion boundary remains owned by Threadsmith.

## Native contracts and clarification

Native skills declare input and output schemas for consistent request/result structures and required tool dependencies for execution-scoped availability. The host checks schemas and supplies registered required tools without changing ordinary session preferences. Structural consistency does not prove semantic correctness or deterministic results. These are Threadsmith host contracts beyond portable instruction/resource packages, not claims that other hosts cannot offer similar extensions.

Required-tool availability does not bypass policy, consent, MCP approval, trust, child restrictions, or exact registration checks. Optional and inherited tools still need ordinary enablement. Required declarations take precedence over optional overlap. An unavailable required dependency stops model work with a reason.

On an interactive surface, a procedure can use the existing `ask_user` tool and receive the answer in its own model history. Manual and model-driven invocation share the ordinary question coordinator and tool lifecycle. Human waiting releases source execution admission and does not consume enclosing automated execution budgets; cancellation still works. Resumption revalidates policy, repository identity and tool registration. A declined answer is reported as such, not invented. Noninteractive and child callers cannot acquire question authority through a dependency. To avoid sibling execution during a human wait, both `ask_user` and `invoke_skill` must be sole model-batch calls.

## Optional native packaged scripts

Native manifests can declare multiple `kind: "script"` assets at flat `scripts/<filename>.csx` paths. Names are case-insensitively unique; declared lengths, hashes, package confinement, and normal verification apply. See [the authoring contract](../skill-authoring.md#optional-native-packaged-scripts).

Repository-contained scripts use repository-relative source paths. External scripts are copied only when a procedure first runs, under `skill-scripts/<session-id>/<package-digest>/` in the active session scratchpad. Copies are reused without overwrite for the session; normal scratchpad cleanup removes them. Script preparation verifies bytes once per workflow request and package digest, reusing only paths/metadata across steps and iterations. A new invocation or resume rechecks integrity. Each step still checks current read authority, and each selected script's captured execution bytes must match its package length/hash before source evidence or worker execution. Preparation admits at most 4 MiB of aggregate declared script bytes and checks available effective C# source limits before copying. Disabled, unavailable, or external-to-repository scratchpads block external script staging with a reason. Nothing is copied at startup.

The procedure model receives `name`/`scriptPath` entries in host-context JSON, not automatically injected script bodies. It selects a filename and passes the supplied path to the ordinary [C# scripting tool](csharp-scripting-execution.md). Staging never runs scripts. Tool dependencies, source limits, cancellation, policy, trust, and approvals remain authoritative; packaging adds no imports, dependency restore, execution authority, or alternate runner. Claude-style resource handling is unchanged.

## Command policy authoring

The maintained `command-policy-authoring` package uses only required `validate_command_policy` and `ask_user` dependencies, with inheritance disabled. Use ordinary inspection, manual, model-driven, and headless entry points. It revises drafts and asks necessary questions within one execution. Only `request` is required initially; omitted `workingDirectory` uses the host repository root, not process cwd or an implicit policy restriction.

A necessary unavailable answer must not be guessed. Required-tool admission still applies when a headless or child surface cannot ask questions. `validated` means exact observed isolated evidence, not authorization or installed-policy compatibility; `incomplete` can complete normally. Resume rechecks admission; a new procedure cannot treat old observations as current checks for changed inputs or bindings. No examples are executed, active policy or saved grants read, configuration written/activated, or grants created. See [guided authoring and manual merge instructions](command-policy.md#guided-authoring-with-the-maintained-skill).

## Catalog scopes and discovery

Threadsmith discovers bounded `skill.json` metadata in deterministic organization, machine, user, repository, and host-maintained catalogs. Startup and `/skills refresh` read manifests only. Instruction, schema, reference, and script bodies remain unopened until explicit verification/invocation.

Default locations:

- maintained: `MaintainedSkills` beside the Threadsmith application;
- machine: `%ProgramData%\Threadsmith\skills`;
- user: `%USERPROFILE%\.threadsmith\skills`;
- repository: `<repo>\.threadsmith\skills` when `skills:repositoryCatalogEnabled` is true;
- organization: `skills:organizationCatalogPath` from repository-excluding trusted configuration.

Use an explicit selector whenever an id is ambiguous:

```text
<id>
<id>@<version>
<scope>:<id>@<version>
<scope>:<id>@<version>+<sha256-digest>
```

An ambiguous selector fails; directory order never chooses authority. Durable invocations pin scope, id, version, and digest.

## Claude-style compatibility sources

Threadsmith also discovers bounded frontmatter from `<repo>/.claude/skills/<name>/SKILL.md` and `%USERPROFILE%\.claude\skills\<name>\SKILL.md`. These entries use `claude:<scope>:<name>` selectors and remain visibly distinct from native packages. Startup and refresh do not load instruction bodies or supporting resources.

`/skills verify claude:<scope>:<name>` activates only that candidate, confines and hashes every eligible file, and reports the exact immutable digest without enabling it. `/skills enable` repeats that verification, then writes the exact digest/publisher/source decision to the same repository-excluding `%USERPROFILE%\.threadsmith\skill-policy.json` used by native packages. `/skills disable` records an exact deny. A source byte/path change creates a different identity and blocks old exact selectors and resume checkpoints.

`/skills use`, headless invocation, and `invoke_skill` project the selected snapshot into a single bounded `invokeProcedure` workflow. Model-driven `invoke_skill.input` carries the native JSON value matching the inspected schema; object and array inputs are never quoted JSON documents. Schemaless Claude-compatible skills use a bounded task string. Instructions and host-selected text resources are sanitized and token-bounded; executable/binary resources remain digest inputs but inert. Mapped tools are optional advisory requirements and still pass through current registry, repository, trust, phase, consent, and central tool-pipeline policy. Unsupported hooks, fork/agent requirements, dynamic shell injection, and unmapped behavior never gain authority.

## Trust, verification, and enablement

Discovery does not establish trust. Explicit verification:

1. re-reads the manifest and rejects discovery/verification TOCTOU changes;
2. confines every path and rejects traversal, alternate streams, links/reparse points, missing/undeclared files, and size/count overflow;
3. checks every declared byte length and SHA-256 hash;
4. applies revocation before trust;
5. verifies an ECDSA P-256 SHA-256 detached signature against repository-excluding trusted signer keys, or checks an exact digest/publisher/source allowlist tuple.

A trusted signature establishes origin/integrity but does not automatically enable a third-party package. `/skills enable` writes an exact package authorization to `%USERPROFILE%\.threadsmith\skill-policy.json`; `/skills disable` records an exact deny. Maintained packages are enabled after integrity verification unless explicitly disabled or marked `disabledByDefault: true`. The latter require `/skills enable` for the exact selector, including after a digest change. An explicit disable takes precedence. `/skills verify` immediately updates the Skills dialog, `/skills list`, and `/skills inspect` without changing policy. Startup and explicit catalog refresh remain metadata-only. The next list, inspect, or management-dialog request revalidates maintained packages and candidates with persisted enablement decisions, then displays their restored state. Model-facing `inspect_skill` listing/search calls the same `ListSkillsCommand` handler as `/skills` before filtering to enabled, verified entries; neither path depends on opening the other first. Exact allowlists, enabled selectors, trusted signer keys, organization-wide denied skill ids/publishers, revocations, and organization catalog paths are never accepted from repository configuration. Revocation dominates lower-scope enablement at the next verify/action/resume boundary.

`/skills install <archive-path> <source>` imports a pre-authorized ZIP through a same-volume quarantine with bounded compressed/extracted sizes and file counts, non-executing extraction, full verification, and content-addressed atomic installation. Installing a newer archive leaves older immutable versions present; pin the new selector to adopt it, or pin an older selector to roll back. `/skills uninstall` removes only exact user-scope packages and refuses pinned packages or packages retained by active workflows. Public marketplace, network download, and automatic dependency restore are not provided.

## Interactive commands

Bare `/skills` opens the same retained tree dialog as Tools. Packages are grouped by **Claude / Native**, then **Maintained / Organization / Machine / User / Repository** as present. Opening restores previously selected candidates through the same integrity and policy checks used by explicit verification; unrelated candidates remain metadata-only. Arrows navigate and expand/collapse; type to filter; F2 shows details. **Space** enables/disables one package or the filtered members of a group through normal host checks. If any eligible member is enabled, Space disables the group; if none is enabled, it enables the group. Progress and completion counts show partial outcomes, including rejected packages. During a toggle batch, Esc stops after the current package finishes and keeps the tree open. **F3 → Verify** verifies one package or the filtered group and updates status in place. Maintained verification can enable a package under existing policy; unsigned Claude verification alone does not grant enablement. Esc during verification cancels the remaining work and keeps the tree open; closing preserves completed changes.

Use `/skills list` for text output. All explicit subcommands remain available:

```text
/skills
/skills list [text]
/skills refresh
/skills inspect <selector>
/skills provenance <selector>
/skills install <archive-path> <source>
/skills uninstall <selector>
/skills verify <selector>
/skills enable <selector>
/skills disable <selector>
/skills pin <selector>
/skills use <selector> <json-input>
/skills status <invocation-id>
/skills continue <invocation-id> <host-result-json>
/skills resume <invocation-id>
/skills cancel <invocation-id>
```

`use` validates input against the package's bounded schema, resolves current phase/trust/tool/model/host requirements, pins the immutable package, and loads only the current step's verified assets. If a required asset cannot fit the content budget, invocation fails; optional reference material is omitted deterministically. A completed interactive invocation prints its bounded output after the status summary. All manual, model-driven, and internal skills use checkpoint events in the existing tool/MCP activity collection and renderer. A manual invocation shows one live `SKILLS` block with invocation identity, bounded phase progress, and optional elapsed time. A model-driven invocation adds progress to its existing `invoke_skill` block. Completion replaces the live activity once; genuine host-input waits release it. Child runs use the same activity projection in their agent tabs. No command wrapper or separate activity store owns skill rendering.

A waiting invocation reports a typed host action. The action remains governed by the normal host boundary. `continue` accepts only host-owned result JSON validated against the waiting step's declared result schema. It must not be used to fabricate approval or validation; adapters call it after the corresponding host command completes.

Headless adapters expose the same refresh/list/verify/enable/invoke/continue/resume/status/cancel commands. Models see `invoke_skill` only through the central tool registry and can invoke only explicit enabled compatible packages during the evidence-collection boundary.

## Workflow safety

Supported workflow nodes include procedure, evidence collection, typed user input, delegation proposal/join, review request, validation and summary. Graphs remain bounded and acyclic. Retired planning and approved-execution node kinds are rejected during package validation.

Procedure model turns advertise tools from their declared or inherited surface and invoke them through `IToolInvocationPipeline`. Each tool call applies the ordinary invocation policy; each model request checks the selected model's capabilities and actual capacity. `contentTokens` bounds loaded package assets; it does not impose a separate character limit on the resulting prompt or tool continuations, which use the selected model's actual wire context window and output reserve. Duplicate identical calls, undeclared tools, unsupported structured outputs, exhausted turn/tool/wall-time budgets, and genuine selected-model context overflow fail closed.

Invalid final JSON or a mismatch with the loaded output schema receives a formatting-only correction within the same procedure invocation and remaining model-turn/wall-time budget. The model retains prior results, but no tools are advertised and any attempted tool request is rejected before execution. Completed operations and recorded artifact side effects are preserved; recovery never reruns the workflow or rewrites its artifacts. Exhausted correction capacity fails with the artifact records retained. Artifact-claim and other downstream policy validation remain authoritative and are not bypassed by formatting recovery.

Native and Claude-compatible procedures may request several tools in one model response. The shared batch preflight checks the entire set before any tool runs, and the existing scheduler runs independent calls concurrently while serializing conflicts under configured limits. Each requested call, including a rejected call, consumes the skill's tool budget. Preflight failures return correlated error results to the same skill model so it can correct and resubmit the complete batch without losing prior evidence. Unexecuted siblings may be resubmitted unchanged; accepted calls retain duplicate protection. Corrections reuse the ordinary batch-correction prompts and remain bounded by existing model-turn, tool-call and wall-time budgets, with no separate skill retry configuration. Invalid arguments, changed registration identities, duplicates, undeclared tools, or a batch exceeding the remaining tool budget stop the batch before execution. Results retain model-request order and distinct call identities even when completion order differs; ordinary tool lifecycle events and cancellation still apply.

The advertised tool IDs are the package's declared or inherited available IDs intersected with the invoking context's non-empty `tools:allow`, excluding `tools:deny` and respecting deny-all policy. Manual and explicitly host-resumed procedures refresh session context before model turns and tool calls. Nested procedures retain the calling request's captured authority and exact registrations while applying ordinary per-call policy. If the intersection is empty, it explicitly denies all tools rather than treating an empty list as unrestricted. Other policy fields remain in effect. For example, `tools:allow = ["invoke_skill", "read_file"]` permits an eligible skill to use a declared `read_file`, but declaring `search` does not authorize it. The existing meaning of an absent or empty configured allowlist is unchanged.

Skills confer no additional write authority. Model procedure calls use the ordinary tool pipeline; source edits use exact-diff authorization and the shared transaction owner. Delegated children retain their validated authority. An eligible child can inspect and invoke native or Claude skills through `inspect_skill` and `invoke_skill`; this is conditional tool admission, not a general workflow permission. Read-only children remain read-only inside every procedure step. Required native helpers must pass child policy, and other inherited or requested tools remain bounded by the exact caller snapshot. Missing or denied requirements reject before procedure model work. A skill cannot acquire an undeclared privileged tool, parent-only question authority, `pr_fetch`, or `delegate_agents`. Host-action workflow steps are unavailable to children.

Inline skill work retains the child's run identity, cancellation, paths, shared budget and evidence accounting without another agent slot. Child-origin checkpoints cannot be resumed or continued against parent session authority; a new invocation must receive fresh child admission.

Each actual model request owns its advertised registration and scope snapshot through tool execution and descendant joins. A nested native skill retains that invoking scope and model/reasoning, intersected with current session authority. The snapshot is released when the calling request finishes and is not persisted in the workflow checkpoint. Explicit host resume or continuation performs the existing fresh admission against current session authority, package pins, frozen model, and recomputed tool availability. Saved tool IDs are not authority. The model's trusted or effective provider route remains frozen with its profile through nested invocations and host continuation, independently of refreshed tool authority. Manual skill invocations use the active session context. All paths use the shared model usage projection and tool/skill lifecycle renderer.

## Maintained packages

- `csharp-code-format` (C# Code Format) — disabled by default. Requires `TrustedMutation`, `read_file`, `edit_source` and `ask_user`. It uses inherited read-only Git inspection for change scopes and optional `pr_fetch` for PRs. The procedure checks its edits without running tests and changes only comments and blank lines inside non-test C# methods, properties and constructor bodies. Each eligible member must span at least 10 lines.
- `implementation` (Implementation) — executes a supplied `instructions` string using the caller's available tools and ordinary approvals. It asks about material uncertainties when `ask_user` is available and uses relevant specialists through `delegate_agents` when permitted, with direct review or another authorized reviewer as a fallback. It addresses verified in-scope findings and reports any unfinished work, validation or review gaps, and outstanding user actions. See [usage and examples](../user-guide.md#implementation).
- `fix-analyzer-warnings` — verifies supplied diagnostics and returns bounded advisory remediation findings; it never adds blanket suppression or edits directly.
- `upgrade-package` — assesses a Central Package Management upgrade and proposes compatibility, rollback, build, and test steps; it never restores or accesses the network implicitly.
- `review` — gathers change evidence, calls the ordinary `delegate_agents` tool for five prompted specialists, and synthesizes their responses through the model procedure.
- `threadsmith-docs-help` — answers natural Threadsmith usage and authoring questions from the packaged `ThreadsmithDocs` bundle. It receives only `search` and `read_file`, both rebound to that bundle, and returns bounded local citations or an explicit documentation gap. The host strictly validates bundle confinement and cited path/range existence. It canonicalizes headings when available, opportunistically expands recognizable snippet elisions, and normalizes status/citation consistency. Presentation-level model choices do not fail an otherwise valid cited answer.

They use the same manifest, hash, schema, content loader, model/tool, workflow, persistence, and event pipeline as third-party packages.

When `invoke_skill` is available and this maintained package is compatible, ordinary model guidance prefers it for Threadsmith commands, configuration, context, providers, operations, troubleshooting, and authoring questions. No documentation-specific tool is added to ordinary requests. The local docs remain help evidence rather than policy; current host checks, user instructions, and repository instructions stay authoritative.

Documentation reads use a bundle-scoped policy derived from the caller's current authority. Tool denials and the live repository policy generation still apply; the bundle scope grants no writes, process execution, network access, or session scratchpad access.

## Persistence and recovery

SQLite migration 5 stores exact verification provenance, immutable pins, and versioned workflow checkpoints. Checkpoints retain invocation/session/run/workspace identity, scope/id/version/digest, catalog generation, canonical input, trust/phase, selected model/tools, effective budget, completed steps, attempt/generation, status, and next legal action.

Resume re-resolves the exact package and revalidates manifest/assets, revocation, enablement, tool/model/trust/phase compatibility, schemas, and budgets. It never switches to a newer version. Waiting host actions require `continue`; completed or already-running invocations cannot resume. Cancellation writes an inspectable safe boundary. Prior-generation work cannot become authoritative.

## Diagnostics and privacy

Events and persisted records contain immutable identity/digest, scope/source, verification state/reason, workflow status, generation, and next action. They do not include full private instruction bodies, raw model payloads, hidden reasoning, or secrets. Loaded content and tool/model output pass through the existing sanitizer and bounded artifact/context policies.

## Focused code review

For a walkthrough with Threadsmith examples, specialist responsibilities, and report sections, see the [code review user guide](../code-review.md).

`/skills use Maintained:review@1.0.0 {"mode":"remoteBranch","repository":"https://example.org/team/repo.git","branch":"feature","baseBranch":"main"}` invokes the selected TUI model. Current-branch and special-instruction inputs remain supported, as do optional paths and requirements documents.

Edit `prompts/Skill-Review.md` to change acquisition, delegation, structured response guidance, synthesis and delivery, then restart to reload that prompt asset. Ordinary reviewer personas now come from verified `agents/<id>/persona.md` packages, not edits to the legacy flat child-role prompt files. Follow [agent authoring](../agent-authoring.md) for asset lengths/hashes, changed-digest verification and approval, reserved shipped IDs and custom package installation. Shipped source personas remain single-source publish inputs; replacing one is not a way to bypass package verification or add a same-ID user override.

All reviewers receive the existing shared `System-RepositoryInspection.md` guidance: start with changed files and requirements, read enough target context together, reuse evidence, and follow dependencies for concrete review questions. They finish when assigned coverage is assessed and report unresolved limits. Introduced or worsened defects remain Issues; relevant pre-existing concerns go in Observations unless a broader audit was requested. The five specialist output schemas and final report sections are unchanged.

The review prompt gathers a compact handoff and immediately delegates all five specialists in one call. Remote-branch reviews inspect fetched refs with `git diff` and `git show` while preserving the active branch, index and working tree; this constraint is passed to every specialist. Test execution belongs to TestReviewer and requires an already available matching environment that preserves the invoking checkout. Otherwise the report states the test limitation. These are model instructions under existing tool policy, not a new Git sandbox; final report saving to `.inbox` remains permitted.

The review skill declares `delegate_agents` as required; the host can supply its execution-scoped availability without manual enablement, while normal delegation authority still applies. Enable any optional tools you want the model to use. The skill inherits the caller's normally enabled tool surface under its normal policy; it can choose Git tools or `run_process` for acquisition. Remote fetch guidance requests only branch tips and no history, but requires an actually available tool with the necessary trust, executable allowlist, and approval configuration. There is no hidden fetch path. Tools and child agents use their ordinary lifecycle, logs and UI. Children use configured role models or the frozen root model/reasoning as fallback. Inherited children can run tests only with the necessary tool declarations and caller authority. Skill use is conditional on the child admission and per-step restrictions described above; the maintained `review` skill itself is not child-eligible because it requires delegation. Tools marked `SubagentAvailable = false`, including `delegate_agents`, are excluded from child inventories and remain absent in child-invoked skills.

The model reads code and configuration, assesses possible credential markers without exposing values, and synthesizes the child responses into Markdown. The prompt directs it to save with `write_file` and explicit content when `.inbox` exists, otherwise return the report; a failed save must be explained. It also directs the model to report missing specialist coverage and set `succeeded` to false when all specialists fail. The generic manifest maps that flag to failed/red skill status. There are no review-specific host checks for role coverage or inbox existence. `write_file` retains its ordinary configured-folder and parent-directory behavior.

Manual and headless invocation display the skill response. Conversational `invoke_skill` returns it as an ordinary tool result for the outer model to use in its answer; there is no direct canonical-report interception. Committed reviews should use resolved commit SHAs for Git reads. Live working files can change between reads, so keep that scope stable or repeat affected inspection after edits; the skill has no frozen-file capture engine.

There is no private review cache or custom recovery path. Ordinary invocation checkpoints retain results. Explicit resume reruns the failed procedure; it may repeat model and tool work. Old package checkpoints cannot silently bind to changed package content.

Native invocation host ceilings are configured in trusted `skills:budget` configuration (defaults: 64 model rounds, 128 tool calls, and no execution deadline). Like `agents:delegation:childBudget:wallTime`, `skills:budget:wallTime` accepts a positive duration such as `"00:10:00"`; omission or `"00:00:00"` disables the host deadline. The shortest positive host or package duration wins; a zero on either side does not override a positive limit on the other. Explicit caller budgets are retained. Human clarification waiting is excluded from the active execution allowance and does not restart it. `invoke_skill` has no dedicated second timer; ordinary tool and caller limits still apply. Child concurrency and budgets use the ordinary agent configuration.
