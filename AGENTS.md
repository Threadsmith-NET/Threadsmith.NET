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

## Documentation and architecture

- **Published documentation:** `docs/` is for documentation shipped with the application and available to documentation search when enabled. Keep task-specific plans, progress notes, and validation reports out of published documentation.
- **Architecture decisions:** `docs/architecture/` contains the repository-owned ADRs and architecture contracts. Changes must remain consistent with accepted ADRs, guardrails, and implemented contracts.

## C# guardrails — READ BEFORE WRITING C#

**Before writing or modifying any C#, read and follow `docs/guardrails/portable-csharp-guardrails.md`.** The guardrails file is authoritative.

## Binding working rules

- **Keep project folders aligned with the filesystem.** Display source files under their physical folder names. Use MSBuild `TargetPath` for a different build or publish destination.
- **Use the active Git checkout.** Confirm that `git rev-parse --show-toplevel` matches the user's active checkout before edits, builds, tests, or publishing. Work directly there; do not substitute copied source trees, snapshots, or another checkout found by name.
- **Distinguish script execution from direct shell commands.** An approved repository script may use file-writing cmdlets such as `Set-Content`, `Add-Content`, or `Out-File` internally. Do not confuse that with submitting those cmdlets directly through `run_process`, or infer that a script was blocked merely because its source contains a denied cmdlet. Report the actual launch and exit result.
- **Don't Repeat Yourself (DRY).** Reuse the established execution path and extend it when needed. An alternate path requires a concrete technical reason; special authorization or context alone does not justify separate lifecycle, tool, delegation, or presentation machinery. Prefer extend existing classes, implement existing interfaces (extend if needed). 
- **Propagate `CancellationToken`** through every async boundary. Roslyn/MSBuild APIs that are non-cooperatively cancellable use the abandon-and-discard pattern with a bounded-wait backstop.
- **Return host-owned DTOs across subsystem boundaries.** No model-provider SDK, Roslyn, extension, or terminal-library types leak into domain events, persistent state, or public projections.
- **Keep extension types out of durable host state** and out of public projections.
- **Use `AssemblyLoadContext`, not `AppDomain`,** for extension unloading. `AssemblyLoadContext` is an isolation/unload mechanism, **not** a security boundary.
- **Keep terminal-library types out of core and extension contracts.** The interactive terminal is a projection of engine state; headless and interactive runs produce identical results.
- **Do not stage, commit, push, or do destructive Git operations unless explicitly requested.**

## Testing Guidelines

When adding or running tests, read and follow `TESTING-GUIDELINES.md` for test design and verification.

## PR validation gate

Before preparing, submitting, or validating a PR or follow-up push, read and follow `PR-VALIDATION.md` for the required gate and CI checks.

## Adversarial review

When reviewing implementation changes, read and follow `ADVERSARIAL-REVIEW.md` for the review checks and evidence expectations.

## Dependency direction

Enforced by the `tests/Threadsmith.Architecture.Tests/Architecture/DependencyDirectionTests.cs` architecture test, which parses the explicitly enumerated product and host projects listed in the test (`_productProjects` under `src/`; new or extension-implementation projects are not auto-discovered) and fails the test suite when a wrong reference is added:

- `Threadsmith.Core` references no UI, no Roslyn, no terminal libraries, no model-provider SDK, and no extension implementations.
- `Threadsmith.Extensions.Abstractions` stays small + stable; references no host implementation.
- Extension implementations reference `Threadsmith.Extensions.Abstractions`, **not** `Threadsmith.Extensions.Runtime`.
- `Threadsmith.Interaction` owns frontend-neutral interactive coordination and references no terminal library; concrete frontends depend on it, never the reverse.
- `Threadsmith.Tui.TuiKit` references only `Threadsmith.Interaction` and no persistence implementations.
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
