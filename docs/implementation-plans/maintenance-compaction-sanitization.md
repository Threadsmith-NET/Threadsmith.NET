# Compaction sanitization recovery

**Status:** Complete
**Delivery track:** Maintenance
**Prerequisites:** Existing shared active-turn compaction and output sanitization.

## 1 Objective
Prevent recoverable summary redaction from repeatedly blocking context compaction.

## 2 Architectural Context
Main and child runs share `ActiveTurnCompactor` and its host-owned validator.

## 3 Scope
Sanitize the rendered replacement, validate it, and use the exact accepted content and hash.

## 4 Non-Scope
Global credential detection, model selection, pressure thresholds, and deployed prompt text.

## 5 Current State
A summary containing `authorization:` followed by a source path triggers secret redaction. Previously any sanitizer change rejected the entire replacement, retaining growing history until capacity failed.

## 6 Proposed Design
Return accepted sanitized content from the existing validator. Construct the summary from that content instead of rendering the original candidate again. Retain source, schema, authority, size, and downstream savings checks; require nonempty sanitized summary text.

## 7 Public Contracts
The host-owned validation result exposes optional `SanitizedContent`; successful results must provide it. Retain existing rejection enum values for historical compatibility.

## 8 Project/File Changes
Shared context compaction, focused conversation-context regressions, and Scenario I.

## 9 Ordered Tasks
1. Reproduce rejection using a source-reference summary and a synthetic credential.
2. Carry sanitized content through validation and summary construction.
3. Verify regressions and shared main/child consumers.

## 10 Testing
Deterministic model fixtures cover repaired summaries, matching content hashes, preserved coverage/file metadata, empty normalized text, and authority markers exposed by control removal. On Windows with the repository .NET 11 SDK, conversation-context passed 54 tests, planning passed 176, and parallel agents passed 296 using `dotnet test --project <project> --no-restore`. Scoped whitespace verification passed. Scoped analyzer checks report existing auto-property suggestions in unchanged candidate-attempt code and the `CountingCandidateAttempt` fixture. No live provider or installed-application validation was performed.

## 11 Security/Permissions
Credentials remain redacted. Check authority markers both before and after sanitization. Keep host-observed coverage and file inventories exact; no tool or mutation authority changes.

## 12 Observability
Use existing compaction completion/rejection events and sanitized summary hashes. Do not log candidate credentials.

## 13 Migration/Compatibility
No stored-data or configuration migration. Running installed instances require an updated build to acquire the fix.

## 14 Acceptance Criteria
Scenario I: redaction alone does not reject compaction; accepted replacements use sanitized content and matching hashes.

## 15 Risks
Conservative credential detection may still redact harmless prose. Host-owned file inventories remain available, and useful summary text can now survive that redaction.

## 16 Documentation
Update Scenario I and add this navigation entry. Existing manual workflows are unchanged.

## 17 Open Decisions
None.
