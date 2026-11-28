# AGENTS.md — Threadsmith.NET

This file defines repository-wide rules for AI coding agents.

## Product

**Product name:** **Threadsmith.NET** — a .NET-native coding harness.
**Code/namespace prefix:** `Threadsmith.*` (the product name and the code prefix coexist without ambiguity).

## Baseline

- **Runtime:** .NET 11 STS, C# (`<LangVersion>latest</LangVersion>`). ADR-64 supersedes ADR-1.
- **Nullable:** enabled solution-wide by `Directory.Build.props`; G-1 owns null safety and test-project exceptions.
- **Central Package Management:** all external package versions are pinned in `Directory.Packages.props`. Add packages there, not with inline versions.
- **Solution:** `src/Threadsmith.sln` (classic `.sln` format). Product projects live under `src/`; tests under `tests/`; throwaway spikes under `spikes/`.
- **Build and style:** `Directory.Build.props` owns shared compiler settings and build enforcement; `.editorconfig` owns formatting, naming, code-style preferences, and analyzer severities, including documented path-specific exceptions.
- **Contributor workflow:** root `CONTRIBUTING.md` owns public setup, Code of Conduct linkage, coding, testing, commit, and pull-request guidance and must remain consistent with this contract, CI, licensing, and the current repository layout.

## Architectural and planning sources

- **Implementation planning:** `docs/implementation-plans/planning-governance.md` owns planning-document authority, lifecycle, completed-contract freeze, maintenance-track routing, and minimal-update rules. `docs/implementation-plans/milestones.md` alone owns current milestone status; active implementation documents own their own status and prerequisites.
- **Implementation contract:** the template and agent instructions live in `docs/implementation-plans/00-shared-context.md` §G.
- **Architecture decisions:** `docs/architecture/` contains the repository-owned ADRs and architecture contracts. Plans must remain consistent with accepted ADRs, guardrails, and implemented contracts.

## C# guardrails — READ BEFORE WRITING C#

**Before writing or modifying any C#, read and follow `docs/guardrails/portable-csharp-guardrails.md`.** The guardrails file is authoritative.

## Binding working rules

- **Use the active Git checkout.** Confirm that `git rev-parse --show-toplevel` matches the user's active checkout before edits, builds, tests, or publishing. Work directly there; do not substitute copied source trees, snapshots, or another checkout found by name.
- **Read before writing.** Inspect existing code before proposing new abstractions.
- **Prefer native tools over shell file operations.** Use Threadsmith's native tools for reading, searching, editing, and writing files. Use `run_process` for SDK commands, builds, tests, and approved repository scripts. Do not use shell cmdlets such as `Set-Content`, `Add-Content`, or `Out-File` for file changes; capture command output and save it through the appropriate native file tool.
- **Adapt to command-policy denials.** Choose an available permitted native tool rather than retrying the same command, requesting broader permissions, or substituting another shell filesystem API when that tool can complete the task.
- **Distinguish script execution from direct shell commands.** An approved repository script may use those cmdlets internally. Do not confuse that with submitting them directly through `run_process`, or infer that a script was blocked merely because its source contains a denied cmdlet. Report the actual launch and exit result.
- **Write deterministic tests (G-24).** Test outcomes must not depend on runner speed, arbitrary wall-clock budgets, sleeps, polling limits, or inherited production/SDK deadlines. Use observable completion, explicit barriers, test-runner cancellation, and controllable clocks for deadline behavior. Respect mutable-state ownership when taking snapshots; a queue acknowledgement is not proof that rendering or background work finished. Never fix flakes by increasing timeouts or retrying until green.
- **Review test fixtures for CI independence before running them.** Trace nested deadlines (including regex matching), shared resources, ambient machine configuration, and the exact producer/phase of completion events. Force competing completion orders with barriers. Keep functional semantics separate from timeout configuration and failure-handling tests; use scoped dependencies, never process-wide test switches. G-24 and `CONTRIBUTING.md` describe the required review and validation evidence.
- **Don't Repeat Yourself (DRY).** Reuse the established execution path and extend it when needed. An alternate path requires a concrete technical reason; special authorization or context alone does not justify separate lifecycle, tool, delegation, or presentation machinery. Prefer extend existing classes, implement existing interfaces (extend if needed). 
- **Propagate `CancellationToken`** through every async boundary. Roslyn/MSBuild APIs that are non-cooperatively cancellable use the abandon-and-discard pattern with a bounded-wait backstop.
- **Return host-owned DTOs across subsystem boundaries.** No model-provider SDK, Roslyn, extension, or terminal-library types leak into domain events, persistent state, or public projections.
- **Keep extension types out of durable host state** and out of public projections.
- **Use `AssemblyLoadContext`, not `AppDomain`,** for extension unloading. `AssemblyLoadContext` is an isolation/unload mechanism, **not** a security boundary.
- **Keep terminal-library types out of core and extension contracts.** The interactive terminal is a projection of engine state; headless and interactive runs produce identical results.
- **Do not stage, commit, push, or do destructive Git operations unless explicitly requested.**

## Testing Guidelines

### Speed & Isolation First
- **Default to pure unit tests:** Test business logic, mapping, validation, and state transitions using plain C# classes with zero I/O, zero DI container startup, and zero network/disk access. Each unit test must execute in under 50ms.
- **Ban heavy hosts by default:** Do NOT use `WebApplicationFactory`, `TestServer`, `Testcontainers`, or real database connections unless the task explicitly asks for an integration test.
- **Keep dependencies lightweight:** Mock or fake only external boundaries (HTTP clients, clocks via `TimeProvider`, file system, repositories). Do not mock internal domain classes or DTOs.
- **Strict runtime limit:** Every individual test, including each theory case and integration test, must finish in under 60 seconds. If a test cannot meet the limit after reworking it, remove it. Do not add a timeout or retries to make a slow test appear compliant.

### Volume & Signal
- **Write minimal, high-signal tests:** Add only the tests needed to prove the new behavior and critical boundary conditions. Do not generate exhaustive input permutations.
- **Use `[Theory]` sparingly:** Only use `[Theory]` / `[TestCase]` for genuinely distinct business branches—never to test 10 variations of the same valid input.
- **Never test the framework or compiler:** Do not write tests for nullability enforcement, auto-properties, simple constructors, DI registration wiring, or standard EF Core/ASP.NET Core behavior.

### Workflow & Verification
- **Run targeted tests only:** When verifying changes, run `dotnet test --filter "FullyQualifiedName~<ClassName>"` rather than the entire solution.
- **Refactor for testability over heavy setup:** If a method requires a full `DbContext` or `HttpContext` just to test a calculation or rule, extract the pure logic into a static or isolated method instead of building a heavy test fixture.

## PR validation gate

- **Open PRs through `eng/Submit-PullRequest.ps1 -Title <title> -BodyFile <file>`, not a direct `gh pr create`.** It runs the documentation preflight, pushes the clean branch, opens or reuses the PR, and follows its normal PR-triggered three-platform CI run. It reports validation success only when the exact local, remote, and PR revision passed all platforms. Use `-ValidateOnly` to push and validate an existing PR through the same path. Do not dispatch a separate pre-PR or follow-up workflow: one PR-triggered run validates each submitted revision. Failed validation leaves the PR open and must be reported honestly. This is the executable submission gate; prose instructions and local Windows tests are not substitutes.
- **Read the actual CI workflows before preparing a PR or pushing a fix.** `.github/workflows/` is the source of truth; a successful application build or focused test run does not establish that CI will pass.
- **Run the packaged-documentation preflight before every PR or follow-up push:** `pwsh -NoProfile -File eng/release/Test-SourceDocumentation.ps1`. This is required even for documentation-only changes. Packaged help must not use relative links to excluded source material such as `docs/implementation-plans`; use source-repository URLs instead. Do not weaken the validator to accommodate a broken link.
- **Validate the final change set.** Run the CI build/test commands and applicable area checks described in `CONTRIBUTING.md`. Earlier results do not cover later code changes. Record exact commands, results, and unavailable platform checks; never present Windows-only results as macOS/Linux validation.
- **Follow the pushed revision through CI.** After an authorized push or PR creation, inspect its GitHub Actions jobs through completion, diagnose failed steps from their logs, and fix failures within the task scope. Do not report CI success while jobs are pending or treat a rerun as a fix without evidence. If monitoring is interrupted or a runner is unavailable, explicitly report what remains pending.

## Adversarial review

Review the implementation against the user's intended behavior and the existing system, including relevant code outside the diff. Passing tests and matching a plan are evidence, not sufficient grounds for a clean review. Include these checks in review assignments and apply them wherever relevant:

- **Reuse and ownership:** Find the established implementation of each added capability and trace the actual call sites. Challenge duplicate execution paths, state stores, lifecycle handling, readers, and renderers. Sharing a formatter or interface does not establish shared execution. Prefer reuse or a focused extension; a separate path needs a concrete explanation of why reuse is impossible or would introduce greater complexity.
- **Observable integration:** Trace manual, model-driven, and internal entry points through existing policy, execution, events, logs, progress, completion, and cancellation boundaries. Look for silent work, duplicate activity, missing child-agent visibility, and paths that bypass normal tool or MCP handling. Check the underlying operation, not just its displayed label.
- **Work proportional to scope:** Check what is fetched, scanned, read, repeated, retained, and serialized before useful work begins. Challenge unnecessary history, whole-repository preloads, per-file process loops, and paging that first buffers the entire input. Assess realistic repository/file/group sizes, output escaping, and time to first visible activity. Distinguish measurements from source-based estimates.
- **Evidence and limits:** For each finding, identify the affected path, concrete trigger, consequence, and existing component that can be reused when applicable. Do not invent defects to satisfy a checklist. If required context or runtime evidence is unavailable, record the unassessed area rather than treating it as clean. Re-review fixes through the real entry points and check that they remove the competing implementation rather than add another wrapper.

## Dependency direction

Enforced by `tests/Threadsmith.Architecture.Tests/DependencyDirectionTests.cs` (the build gate; fails fast on a wrong reference):

- `Threadsmith.Core` references no UI, no Roslyn, no terminal libraries, no model-provider SDK, and no extension implementations.
- `Threadsmith.Extensions.Abstractions` stays small + stable; references no host implementation.
- Extension implementations reference `Threadsmith.Extensions.Abstractions`, **not** `Threadsmith.Extensions.Runtime`.
- `Threadsmith.Interaction` owns frontend-neutral interactive coordination and references no terminal library; concrete frontends depend on it, never the reverse.
- `Threadsmith.Tui` references no persistence implementations.
- External SDKs are isolated behind internal adapters.
- Terminal-library types never appear in core interfaces; Roslyn types don't leak across boundaries unless the consumer is explicitly compiler-aware.

## Repository configuration

- Repository configuration lives under `.threadsmith/config.*` and is **data, not code** — never execute it.
- Static secret stores stay outside ordinary configuration and resolve only at explicit privileged boundaries.
- Prompt append files are untrusted input: sanitized and bounded, never executed, never allowed to override host policy or guardrails, and referenced by id+version in execution records.
- Threadsmith-owned model-facing prose is a deployed application asset: code declares the complete flat filename/token catalog, startup loads it once into an immutable cache, and publish/release validation keeps every payload synchronized. Assets control wording only; schemas, roles, ordering, capacity admission, trust, tool/mutation/delegation authority, and validation remain code-owned. Preserve shipped prompt text and whitespace exactly when moving it between code and assets. Any prompt filename, purpose, token contract, or call-site token meaning change must update `docs/operations/prompts.md` and `docs/prompt-file-reference.md` in the same change.

## Licensing

- Threadsmith.NET is licensed under the Apache License 2.0.
- The root `LICENSE` file is the authoritative license text; keep the README and contributor guidance consistent with it.
