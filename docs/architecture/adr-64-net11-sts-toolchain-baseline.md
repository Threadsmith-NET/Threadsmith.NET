# ADR-64: .NET 11 STS toolchain baseline

- **Status:** Accepted
- **Date:** 2026-11-28
- **Supersedes:** [ADR-1](adr-01-net10-lts-target.md)

## Context

The asynchronous source-edit feedback path, build analyzers, semantic workspace, and scripting worker must use one compatible Roslyn family. Roslyn 5.12 is supplied by the .NET 11 SDK compiler, while Microsoft.Build 18.12.2 targets .NET 11. Keeping the earlier .NET 10 baseline would require a second or conditional compiler family and would reintroduce analyzer/compiler load-version risk.

.NET 11 is an STS release supported through 2028-11-14. Its published end-of-support date matches the former .NET 10 LTS baseline, so the coordinated toolchain upgrade does not shorten the repository's currently published support horizon.

## Decision

- Pin SDK 11.0.100 in `global.json` with `rollForward: latestPatch`, limiting selection to the approved 11.0.1xx feature band.
- Target active product, test, sample, and analyzed-fixture projects at `net11.0`.
- Keep `Threadsmith.Build.Analyzers` and `Threadsmith.SemanticFixtures.Roslyn512` portable at `netstandard2.0`.
- Pin every direct `Microsoft.CodeAnalysis.*` package to 5.12.0 without conditions or a second Roslyn family.
- Pin `Microsoft.Build` and `Microsoft.Build.Framework` to 18.12.2 for compile-time APIs only. Keep runtime assets excluded and private; `Microsoft.Build.Locator` 1.11.2 continues to select the SDK-owned MSBuild runtime before workspace creation.
- Preserve the existing nonpersistent Roslyn workspace composition, analyzer loader, edit-feedback scheduler, and public contracts.
- Remove direct `Microsoft.Extensions.Logging.Abstractions` references made redundant by the .NET 11 shared framework.
- Retain the repository's `LangVersion=latest`, nullable, warnings-as-errors, and analyzer-severity policies.
- Enable runtime-managed async for `.NETCoreApp` projects targeting .NET 11 through the shared `runtime-async=on` compiler feature in `Directory.Build.targets`. Evaluate the condition after project target frameworks are known; portable `netstandard2.0` analyzers and fixtures retain compiler-generated async state machines.

## Consequences

The SDK compiler, build analyzer, semantic workspace, and scripting worker use Roslyn 5.12. Analyzer/compiler CS9057 version skew is avoided without conditional package versions. Active binaries and documentation use `net11.0`; historical records and fixtures that intentionally describe older targets remain unchanged.

.NET 11 is STS rather than LTS. Future runtime upgrades remain explicit architecture decisions. Release runtime evidence and package/license records must be regenerated from the final restored and published closure.

## Validation

The implementation is gated by Release and Debug solution builds, the existing semantic workspace and source-edit feedback tests, the complete repository test command, source-documentation and release-contract preflights, quick-start `--version` launches, package-graph/legal regeneration, formatting, and the normal Windows, Linux, and macOS PR matrix.

## References

- [.NET support policy](https://dotnet.microsoft.com/platform/support/policy/dotnet-core)
- [.NET 11 compatibility changes](https://learn.microsoft.com/dotnet/core/compatibility/11)
- [ADR-4: Roslyn + MSBuild as semantic sources of truth](adr-04-roslyn-msbuild-semantic-truth.md)
