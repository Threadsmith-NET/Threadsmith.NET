# Bounded asynchronous edit feedback

**Status:** Complete
**Delivery track:** Maintenance
**Prerequisites:** Existing versioned source-edit analysis, conversation feedback boundary and diagnostic query tool.

## 1 Objective

Prevent diagnostic floods from making a new conversation continuation exceed model capacity.

## 2 Architectural Context

Reuse the semantic analyzer's retained immutable snapshot, shared analysis projection and ordinary `diagnostic_query` pipeline. No duplicate diagnostic index or background work is introduced.

## 3 Scope

Bound automatic feedback before admission; preserve totals and coverage; expose exact-revision filtered pages; correct the unreviewed-feedback terminal reason.

## 4 Non-Scope

No toolchain migration, restore policy, compaction-policy change or automatic build/test execution.

## 5 Current State

Automatic feedback serialized every retained diagnostic into a never-delivered host message. A large new message could exceed capacity even after compacting all eligible history.

## 6 Proposed Design

Use a 16 KiB UTF-8 payload ceiling with representative errors before warnings/suggestions, explicit omitted counts and bounded strings/scope notes. Keep original evidence unchanged. Extend `diagnostic_query` to read the existing analyzer with effect, revision, owning run and current session/workspace identities. Page filtered results without buffering the entire match set; reject changed revisions.

Capture the original run and analysis together in the existing feedback-consumption operation. Carry that immutable delivery through immediate and deferred conversation feedback; never reconstruct its owner by looking up bookkeeping after consumption. The public analysis-only APIs delegate to the same consumption and wait implementation.

## 7 Public Contracts

Optional edit selectors and page metadata extend existing diagnostic contracts. Native-run queries retain their existing selectors and semantics. Truncation describes delivery only and cannot establish successful validation.

## 8 Project/File Changes

Shared projection in Tools; existing diagnostic query contracts/tool and host registration; conversation feedback and terminal reason; focused mutation tests; prompt references and acceptance scenario C.

## 9 Ordered Tasks

Bound feedback, reuse diagnostic querying, verify full conversation delivery/recovery and ownership, update documentation, then run final checks.

## 10 Testing

Pure snapshots cover a 19,686-error flood, priority/deduplication, escaped oversized text, preserved counts and evidence, filtered pages and stale/foreign owners. A conversation regression uses the existing transactional fixture and fake analyzer/clock to publish feedback at successful tool completion, retrieve an omitted diagnostic through the real tool pipeline and preserve failed validation. No sleeps or wall-clock completion requirements are added.

The conversation regression also covers completed feedback carried into a later ordinary run, both at its initial provider boundary and after completion during its final response. It verifies the original run in the recovery selector, consumption of the delivery entry, and successful omitted-diagnostic recovery through the ordinary tool pipeline. Completion is published synchronously at the tool/provider boundary; fake clocks and runner cancellation preserve CI independence.

Final local verification used Windows and SDK 10.0.404:

```powershell
dotnet restore src/Threadsmith.sln --verbosity quiet
dotnet build src/Threadsmith.sln --configuration Debug --no-restore --verbosity quiet
dotnet test --project tests/Threadsmith.Mutations.Tests/Threadsmith.Mutations.Tests.csproj --configuration Debug --no-build --filter-method "*SourceEditFeedbackProjectionTests.*" "*SourceEditToolTests.*" "*SourceEditCompletionReportingTests.*" "*RetainedEditDiagnostics*" "*ZeroFinalWaitStillRejectsPendingValidation"
dotnet test --project tests/Threadsmith.Architecture.Tests/Threadsmith.Architecture.Tests.csproj --configuration Debug --no-build --filter-class "*DependencyDirectionTests" "*TestTimingArchitectureTests"
dotnet test --project tests/Threadsmith.NativeTools.Tests/Threadsmith.NativeTools.Tests.csproj --configuration Debug --no-build --filter-method "*DiagnosticQueryTool_FlatRunId_SelectsHistoricalRun" "*Tools_ExposeDistinctTypedSchemasAndExploratoryReadOnlyAuthority"
pwsh -NoProfile -File eng/release/Test-SourceDocumentation.ps1
git diff --check
```

Build: zero warnings/errors. Targeted tests: 18 mutation/projection, 80 architecture/timing and two native-tool compatibility cases passed. The runner requires xUnit's method/class filters; VSTest-style `--filter` did not discover these MTP tests. Packaged documentation and diff checks passed. The explicit `dotnet format analyzers src/Threadsmith.sln --no-restore --verify-no-changes --severity info --include src/Threadsmith.Core/NativeValidationToolContracts.cs src/Threadsmith.Tools/NativeValidationTools.cs src/Threadsmith.Tools/SourceEditAnalysisProjection.cs src/Threadsmith.Execution/SourceEditApplication.cs src/Threadsmith.Execution/SessionApplication.ConversationLoop.cs src/Threadsmith.App/HostFoundation.cs tests/Threadsmith.Mutations.Tests/SourceEditApplicationTests.DiagnosticRecovery.cs tests/Threadsmith.Mutations.Tests/SourceEditFeedbackProjectionTests.cs tests/Threadsmith.Mutations.Tests/SourceEditApplicationTests.CompletionGate.cs tests/Threadsmith.Mutations.Tests/SourceEditCompletionReportingTests.cs tests/Threadsmith.Mutations.Tests/SourceEditToolTests.cs --verbosity quiet` check reported existing suggestions in unchanged code and unchanged portions of the relocated projection; it is not a clean analyzer pass. Full-solution tests, macOS/Linux and manual frontend checks were not run.

Review correction verification on Windows, SDK 10.0.404:

```powershell
dotnet build tests/Threadsmith.Mutations.Tests/Threadsmith.Mutations.Tests.csproj --configuration Debug --no-restore --verbosity quiet
dotnet test --project tests/Threadsmith.Mutations.Tests/Threadsmith.Mutations.Tests.csproj --configuration Debug --no-build --filter-method "*RetainedEditDiagnostics*" "*StoppedEditOwnerLeavesFeedbackWithTheResumedRun" "*PausedGoalFeedbackIsClaimedOnceAcrossOverlappingRuns" "*RefreshSettlingDuringFeedbackReadDeliversReplacement" "*FinalFeedbackObservesReplacementRefresh" "*FinalFeedbackWaitPropagatesCancellation" "*ZeroFinalWaitStillRejectsPendingValidation"
dotnet build src/Threadsmith.sln --configuration Debug --no-restore --verbosity quiet
dotnet format analyzers src/Threadsmith.sln --no-restore --verify-no-changes --severity info --include src/Threadsmith.Execution/SourceEditApplication.cs src/Threadsmith.Execution/SessionApplication.ConversationLoop.cs tests/Threadsmith.Mutations.Tests/SourceEditApplicationTests.DiagnosticRecovery.cs --verbosity quiet
pwsh -NoProfile -File eng/release/Test-SourceDocumentation.ps1
git diff --check
```

Both builds passed with zero warnings/errors; all 16 targeted recovery, feedback-claim, refresh, cancellation and zero-wait cases passed. Documentation and diff checks passed. The analyzer command still reports pre-existing informational suggestions in the execution files, including unchanged expressions moved with the feedback wait implementation; it is not a clean analyzer pass. macOS/Linux, full-solution tests and manual frontend checks remain unassessed for the correction.

## 11 Security/Permissions

Reuse tool policy, read-path restrictions and output sanitization. Edit queries require the owning parent session/workspace/run and exact revision. Model-facing diagnostic prose remains untrusted data.

## 12 Observability

Keep full semantic events and original snapshots; show delivery omission/text flags and exact recovery selectors. Report unreviewed feedback without inventing a round-budget failure.

## 13 Migration/Compatibility

No durable migration or configuration change. Missing optional result fields preserve native query output. Superseded semantic evidence remains unavailable rather than reconstructed.

## 14 Acceptance Criteria

Scenario C: oversized feedback reaches the next model request, omitted retained findings remain queryable, and delivery limits cannot hide unresolved validation.

## 15 Risks

Retained snapshots can be superseded by later edits. Query failure must remain explicit; pages cannot mix revisions. A bounded payload does not guarantee that unrelated accumulated context fits every model.

## 16 Documentation

Update prompt payload meaning and diagnostic query instructions in both prompt catalogs, Scenario C and MTP-241; preserve completed milestone records.

## 17 Open Decisions

None.
