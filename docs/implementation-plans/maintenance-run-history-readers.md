# Release run-history readers before yielding

**Status:** Complete
**Delivery track:** Maintenance
**Prerequisites:** Existing mutation-effect persistence and paged recovery enumeration.

## 1 Objective
Prevent cumulative edit-history consumers from holding SQLite readers across nested database operations.

## 2 Architectural Context
`SourceEditApplication.RecordRunOutcomeAsync` enumerates effects and loads snapshot artifacts through another connection. In rollback-journal mode, a pending writer can wait on the outer reader while blocking that nested read.

## 3 Scope
Share bounded page enumeration between run history and unresolved recovery history.

## 4 Non-Scope
Journal mode, database-wide retry policy, monitoring fault suppression, and automatic recovery.

## 5 Current State
Run history previously yielded with a live reader. The observed run reported unavailable cumulative edit evidence and a repository-intelligence SQLite lock failure together after a 30-second stall. The persisted diagnostic does not retain the failing SQLite stack; the reader-lifetime defect is independently reproduced by the regression.

## 6 Proposed Design
Reuse the existing recovery approach: buffer at most 32 metadata records, dispose reader/connection, then yield. Keep stable row ordering and parameterized owner filters in one shared implementation.

## 7 Public Contracts
No signature or durable-schema changes. Cancellation continues through page reads and per-record delivery.

## 8 Project/File Changes
`ExecutionCheckpointStore.Effects.cs` and the existing metadata/recovery regression.

## 9 Ordered Tasks
1. Reproduce a blocked writer while run enumeration is suspended.
2. Share the bounded page reader.
3. Verify mutations and explicitly recover persisted intelligence through the normal command.

## 10 Testing
Windows/.NET 11: all 274 mutation tests passed with `dotnet test --project tests/Threadsmith.Mutations.Tests/Threadsmith.Mutations.Tests.csproj --no-restore`. The regression spans 65 effects and probes writer commits at every yielded record using SQLite directly, without managed busy retries or sleeps; it returned SQLite error 5 before the fix. Scoped analyzer verification reports existing partial-documentation and conditional-formatting suggestions in unchanged lines. A filtered intelligence-operations run discovered no tests in that fixture and provides no validation evidence.

## 11 Security/Permissions
Keep repository/session/run filters and metadata-only payload selection. Do not erase faults directly or bypass observation-gap reconciliation.

## 12 Observability
Retain existing monitoring fault reporting and explicit recovery. No new logging of effect contents.

## 13 Migration/Compatibility
No migration. Updated binaries are needed to acquire the reader fix. The normal headless `/intelligence enable` command successfully reconciled the affected repository and cleared its persisted fault.

## 14 Acceptance Criteria
Cumulative history enumeration permits independent writes between records and does not retain the reader while its consumer reads artifacts.

## 15 Risks
Enumeration uses bounded successive pages rather than a database-wide snapshot, matching recovery history. Finalization owns the run's completed effects; later pages preserve insertion order.

## 16 Documentation
Add this maintenance record and navigation entry; existing user workflows remain unchanged.

## 17 Open Decisions
None.
