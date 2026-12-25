# Prompt File Reference

Stable conversation and direct-edit assets describe exact authorization, ordered source operations and advisory versioned compiler feedback. `Tool-edit_source-Description.md` explains that normal endpoints are repository-relative; only host-enabled YOLO admits absolute or parent-relative external endpoints, with child scope and stale-read checks retained and external endpoints excluded from active-repository compiler analysis. Shared-workspace children also need a same-run read or verified own write before replacing, deleting, or moving an existing explicitly named source file. Prompt overrides cannot enable that bypass. Explicitly requested build/test validation remains authoritative; response completion does not invoke it.

`Tool-write_file-Description.md`, `System-SystemPrompt.md`, and `System-ConversationGuidance.md` route report/data saves through the direct artifact writer. `useLastResponse:true` copies the previous archived answer without regeneration. The write-tool description distinguishes implicit repository access through host-owned `MutationRoots`, narrowed by child scope, from the separate active-scratchpad grant and trusted external grants in `tools.writeFile.allowedFolders`. The compatibility default `[".inbox"]` does not limit repository writes; an empty list denies external exports only. `.inbox` remains the recommended report location. These assets cannot change code-owned authority or bypass safety checks.

This guide explains how Threadsmith uses the editable Markdown files in the deployed `prompts/` directory. It lists the complete shipped catalog by category and defines every case-sensitive `{{Placeholder}}` that Threadsmith may substitute.

For source-owner paths, deployed paths, byte limits, logging behavior, and the authoritative catalog metadata, see [Deployed prompt assets](operations/prompts.md).

`System-RepositoryInspection.md` inserts a validation section in the host-policy message. The main agent gets `System-ImplementationValidation-Writeable.md`; all delegated children get `System-ImplementationValidation-ReadOnly.md`. If you override the shared inspection file, replace its old validation section with `{{ImplementationValidation}}`. `Tool-memories-Description.md` owns ordinary memory action and reconciliation semantics. Skill discovery, input preparation, and execution-state handling are separated across their respective descriptions and result guidance. Seven unused legacy child-output and exploration-limit assets have been removed from the catalog.

`System-ImplementationValidation-Writeable.md` directs the main agent to reuse current, completed background compiler and analyzer evidence for covered documents, rules, and severities. Additional analyzer commands address concrete coverage gaps or explicit requirements; filtering, truncation, and omissions limit reuse. Builds and tests retain their concrete purposes and required gates, and whitespace verification remains separate.

## Packaged role personas

The seven `System-ChildAgent-<Role>.md` sources also supply the exact `agents/<id>/persona.md` bytes declared by shipped agent manifests. There is one editable source per role, no persona template tokens, and no common host-policy text in these packages. Ordinary delegation uses verified package snapshots; the flat role catalog serves only host-owned assignments without a package. See [shipped agent packages](operations/prompts.md#shipped-agent-packages) for source ownership, IDs, integrity updates, and deployment rules. Explorer declares only `run_process` as optional for non-mutating investigation under the parent's permissions, with no edits or writes. Use `toolAccess:"inherit"` when process inspection is needed, otherwise `toolAccess:"readOnly"`. The other six declare `write_file` and `run_process` as optional; only Implementer declares `edit_source`. The review procedure permits all five reviewers to inspect Git and assigns builds and tests to TestReviewer.

## How prompt files are used

Threadsmith loads the complete shipped catalog once during startup. Each file can be replaced through the user or application `repositories/<repository-key>/prompts/<owning-project>/` directory, optionally under `models/<profile-guid>/`. Overrides are excluded from the opened repository itself. Per-file precedence is user model → user all-model → application model → application all-model → shipped. Missing replacements fall through automatically, without approval or enablement settings. The receiving model selects the view independently for parents, children, helpers, fallback, and compaction. See [override paths and precedence](operations/prompts.md#repository-and-model-overrides) for the full layout.

A file is either read as exact text or rendered once by replacing its declared named placeholders with host-supplied values. Replacement is literal and one-pass: placeholder values are not interpreted as more template syntax. Ordinary lookup and model switching use cached text. Restart to reload shipped files; restart or reopen the repository to reload overrides. Files are not watched. Removing an override restores fallback, while an invalid selected file fails loading with its path.

The files control model-visible wording and formatting only. They cannot change tool identifiers or schemas, enable capabilities, grant trust, widen repository or delegated-child authority, approve mutations, select a model, grant network or secret access, or bypass host validation. Do not put secrets in prompt files: rendered content may be sent to the configured provider and appears in explicitly enabled raw-model logs.

Every placeholder name is case-sensitive. Preserve every required marker exactly, including both pairs of braces. A file whose table entry says `None` is exact text and must not contain a `{{...}}` marker. Tokens explicitly labeled optional may be omitted by the caller; Threadsmith then substitutes an empty string. Startup fails before model or tool activity when a required marker is missing or a marker is undeclared, malformed, or otherwise violates the catalog contract. Repeating a declared marker is valid and inserts the same value at each occurrence.

Ordinary delegated children receive a common host-policy message plus their verified package persona as lower-authority User content, after repository Developer instructions. Host-owned assignments without a package retain their legacy System amendment. Personas guide activity without prescribing answer fields, citation identifiers, or a JSON format. Task context, repository instructions, and evidence keep their separate framing. Technical tool errors may receive feedback, but answers are not sent through role-format correction rounds. The joined child response is unparsed text inside host-owned result metadata; inherited children may use explicitly declared `write_file` and `edit_source` only with the caller's exact registrations and ordinary approval and mutation-scope checks. The original Explorer output-policy and format-correction assets have been removed from the catalog.

The child task asset distinguishes its workspace fingerprint from a Git revision. The delegation description distinguishes concurrent children in one `agents` array from sequential tool invocations. It requires explicit plan-only (`readOnly`) or scoped implementation (`inherit`) assignments for implementer and makes the parent responsible for preventing overlapping file edits across itself and all children. Explicit `readOnly` child policy excludes process/code-execution tools; permitted inspection tools can still use their declared executable dependencies. These are descriptions of existing behavior, not additional permissions or scheduling controls.

The repository-inspection tool descriptions, semantic-first correction assets, and shared `System-RepositoryInspection.md` direct agents to use the narrowest sufficient operation: direct `read_file` for a known file, relationship-specific semantic tools for known C# declarations and direct relationships, and scoped search or syntax-pattern inspection for local variables and parameters. File inventory, shell execution, delegation, and broad semantic traversal are not substitutes for one known narrow lookup. Parent and child agents receive the same tool-selection, batching, evidence reuse, and completion guidance. Focused `code_explore` is reserved for unfamiliar or cross-cutting C# behavior, unknown discovery, and multi-hop relationships that one targeted semantic operation cannot establish; its returned source ranges count as already read. Re-reading needs a concrete reason. Semantic evidence must match the reviewed revision; another revision requires ref-based evidence. This is retrieval guidance, not an expansion of tool permissions.

The `Tool-code_explore-OmissionsSection.md` `Items` value also includes unresolved requested filenames and permitted ambiguity alternatives. Sections with no emitted source appear here as compact file/range locations with bounded symbol labels, completeness, and omission reasons. They do not create empty source blocks or claim shown source. Normal source blocks use file/range headings without a duplicate selected-evidence list.

`Tool-code_explore-FileRelevanceSection.md`, `Tool-code_explore-HiddenSelectedEvidenceItems.md`, and `Tool-code_explore-SourceEmpty.md` remain shipped catalog entries with unchanged tokens, but the current Markdown renderer does not use them. Overrides cannot restore these removed renderer calls. Catalog counts remain unchanged. `Tool-code_explore-Guidance-FirstLineBudgetOmission.md` retains `StartLine` and `EndLine`; it describes an allowance that cannot fit a complete line and gives conditional `read_file` recovery guidance.

`Tool-code_explore-ActionFollowContinuation-PartialSource.md`, `Tool-code_explore-Guidance-SourceLineRangeRetry.md`, and `Tool-code_explore-ContinuationRetryQuery.md` describe optional follow-up when omitted evidence is needed to resolve an outstanding question. The tool description and repository-inspection guidance use the same condition. The `Cursor` token remains the exact host-issued replay query, including available file digest and workspace generation.

`Tool-web_search-Description.md` and `Tool-web_fetch-Description.md` explain that search-result hostnames are pre-authorized for public HTTPS fetches during the producing run, whether the model supplies an opaque reference or a raw URL. The `web_request` description preserves these grants for GET, including session-approved and saved user hostnames; other GET URLs still need an existing grant or approval. It documents method (default GET; GET, HEAD, POST, PUT, PATCH, DELETE, OPTIONS), optional UTF-8 body (128 KiB maximum), contentType (default text/plain with a body), separate non-GET Approve/ApproveSession/Deny approval with exact method/URL/body/content-type session scope and no saved-user grant, no non-GET redirect resend, and public HTTPS restrictions. The stable Tool-web_fetch filenames remain unchanged. The search description also lists the four canonical arguments, their limits/defaults, locale and freshness semantics, and a valid JSON invocation example. These assets describe code-enforced validation and authority; editing their wording cannot change argument bounds or grant hostname access.

Common editing rules:

- Back up installed prompt experiments before upgrading; upgrades replace the complete shipped defaults.
- Keep structural punctuation and surrounding Markdown unless you intentionally want to change the rendered presentation.
- Treat inserted values as data. Some values are untrusted user, repository, tool, or child-agent content wrapped by host-owned framing.
- Keep files within the documented size bounds and restart Threadsmith after editing.

## Catalog summary

| Category | Files | Role |
|---|---:|---|
| System prompts | 23 | System policy, stable conversation instructions, request envelopes, and required-output contracts. |
| Context prompts | 34 | Active-turn, summary, steering, advisory source-edit feedback, execution outcomes, and delegated-child context framing. |
| Correction prompts | 28 | Host-authored ordinary tool and malformed-output retry messages. |
| Tool prompts | 201 | Built-in tool descriptions plus model-visible tool results, guidance, omissions, and retry blocks. |
| Skill prompts | 15 | Governed skill discovery, compatibility, workflow, checkpoint, and procedure messages. |
| Provider prompts | 1 | Cataloged provider-specific instructions declared by compiled provider registrations and attached after provider-neutral request assembly. |
| Adapter prompts | 2 | Host policy and fallback prose used around dynamically imported MCP capabilities. |
| **Total** | **304** | Complete deployed catalog after removal of all eight Intelligence and Archeology assets. |

## Categorized file catalog

The placeholder column is authoritative for each file. All listed placeholders are required unless the cell explicitly labels them optional. Follow each placeholder link to its definition in the glossary.

### System prompts

System policy, stable conversation instructions, request envelopes, and required-output contracts.

#### `ChildAgent` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `System-ChildAgent-HostPolicy.md` | Common child guidance for advertised tools, inherited authority without further delegation, shared-workspace coordination, and honest responses. | `None` |
| `System-ChildAgent-Explorer.md` | Explorer role guidance for read-only investigation, including permitted inherited process commands; no writes or edits. | `None` |
| `System-ChildAgent-Implementer.md` | Implementer role guidance for explicit read-only planning or scoped implementation, reuse, file ownership, and honest validation reporting in ASD-STE100 Simplified Technical English (STE). | `None` |
| `System-ChildAgent-SecurityReviewer.md` | SecurityReviewer role amendment for concrete risks and useful fixes. | `None` |
| `System-ChildAgent-TestReviewer.md` | TestReviewer role amendment for assigned test execution, evaluation of observed results, coverage improvements, and explicit execution limits. | `None` |
| `System-ChildAgent-PerformanceReviewer.md` | PerformanceReviewer role amendment distinguishing measured behavior from plausible risks. | `None` |
| `System-ChildAgent-ArchitectureReviewer.md` | ArchitectureReviewer role amendment informed by repository design and applicable documents. | `None` |
| `System-ChildAgent-BugReviewer.md` | BugReviewer role amendment for functional correctness against supplied requirements and acceptance criteria, with evidence reuse and completion guidance. | `None` |

#### `GovernedRequestState` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `System-GovernedRequestState.md` | System framing for `GovernedRequestState`. | [`TaskState`](#placeholder-taskstate), [`GovernedState`](#placeholder-governedstate), [`EvidenceSet`](#placeholder-evidenceset), [`ToolInventory`](#placeholder-toolinventory), [`RequiredOutput`](#placeholder-requiredoutput) |

#### `LegacyRequestEnvelope` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `System-LegacyRequestEnvelope.md` | System framing for `LegacyRequestEnvelope`. | [`SystemPolicy`](#placeholder-systempolicy), [`RepositoryInstructions`](#placeholder-repositoryinstructions), [`ConversationInstructions`](#placeholder-conversationinstructions), [`Task`](#placeholder-task), [`CurrentTurn`](#placeholder-currentturn), [`AdditionalMessages`](#placeholder-additionalmessages), [`RecentTurns`](#placeholder-recentturns), [`ConversationSummary`](#placeholder-conversationsummary), [`RetrievedMemory`](#placeholder-retrievedmemory), [`RepositoryMemory`](#placeholder-repositorymemory), [`GovernedState`](#placeholder-governedstate), [`EvidenceSet`](#placeholder-evidenceset), [`AvailableTools`](#placeholder-availabletools), [`RequiredOutput`](#placeholder-requiredoutput) |

#### `Phase` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `System-ConversationGuidance.md` | Stable inspection/edit guidance, advisory compiler feedback, model-selected builds/tests after compiler repairs, and honest completion. | `None` |

#### `RepositoryInstructions` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `System-RepositoryInstructions-None.md` | System framing for `RepositoryInstructions-None`. | `None` |
| `System-RepositoryMemoryGuidance.md` | Relevance and automatic-history authority boundaries, current-user/source precedence, chronological conflict guidance, and no authority or retention feedback loop. | `None` |
| `System-StandingPreferenceGuidance.md` | Caption for always-included standing-preference memory blocks. | `None` |

#### `RequiredOutput` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `System-ConversationOutput.md` | Ordinary assistant text and advertised tool calls without a phase-specific output protocol. | `None` |

#### `SystemPrompt` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `System-SystemPrompt.md` | Main-agent host authority, ordinary inspection/edit workflow, artifact guidance, and native-tool concept hints. | `None` |
| `System-SkillGuidance.md` | Main-agent docs skill routing, appended only when `invoke_skill` is in the enabled model tool inventory and the maintained `threadsmith-docs-help` skill is enabled and verified. Enablement is checked through the shared skill-listing service on each assembly; missing availability omits the guidance. | `None` |
| `System-RepositoryInspection.md` | Shared parent/child inspection, semantic-tool selection, evidence reuse, change review, code-generation organization, and artifact routing; inserts host-selected validation guidance before artifact routing. | [`ImplementationValidation`](#placeholder-implementationvalidation) |
| `System-ImplementationValidation-Writeable.md` | Main-agent guidance for source-edit feedback, validation coverage, build/test selection, and completion reporting. | `None` |
| `System-ImplementationValidation-ReadOnly.md` | Delegated-child guidance for assigned checks, available evidence, and reporting what remains unverified. | `None` |
| `System-Scratchpad.md` | Conditional main/child guidance for the active session-scoped transient scratchpad through built-in listing, search, read, and write tools. | [`ScratchpadPath`](#placeholder-scratchpadpath) |

#### `ToolInventory` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `System-ToolInventory-NativeSeparate.md` | Fixed governed-request guidance when native tool definitions are supplied separately. | `None` |
| `System-ToolInventory-TextFallback.md` | System framing for `ToolInventory-TextFallback`. | [`ToolId`](#placeholder-toolid), [`Description`](#placeholder-description), [`Schema`](#placeholder-schema) |

### Context prompts

Active-turn, summary, steering, incremental objective planning, and delegated-child context framing.

#### `ActiveRun` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Context-ActiveRun-Steering.md` | Context framing for `ActiveRun-Steering`. | [`Sequence`](#placeholder-sequence), [`SubmittedAt`](#placeholder-submittedat), [`Text`](#placeholder-text) |
| `Context-RepositoryMemory-Refresh.md` | Current memory snapshot appended after completed tool results while preserving provider replay history. | [`Text`](#placeholder-text) |
| `Context-ExecutionOutcome.md` | Authoritative disk-effect outcome archived as historical data at ordinary completion or failure, without automatic validation; bounded changed paths, any recorded validation evidence, artifact reference, and residual risks. | [`OutcomeJson`](#placeholder-outcomejson) |

#### `ActiveTurnCompaction` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Context-ActiveTurnCompaction-Initial.md` | Initial parent/child working notes, retaining useful evidence-ID associations. | `None` |
| `Context-ActiveTurnCompaction-OutputContract.md` | Working-note headings for parent and child compaction; file inventories are managed separately. | `None` |
| `Context-ActiveTurnCompaction-System.md` | Context framing for `ActiveTurnCompaction-System`. | `None` |
| `Context-ActiveTurnCompaction-Update.md` | Updated parent/child working notes, retaining useful evidence-ID associations. | `None` |
| `Context-GoalContinuationStatus.md` | Reads the worker's sanitized final reply or a bounded closing excerpt marked `replyPrefixOmitted`. Returns CONTINUE for explicit actionable unfinished work, STOP for reported completion, and WAIT for questions, blockers, or ambiguity so unfinished goals stay open. | `None` |
| `Context-GoalWorkContext.md` | Explains the worker's optional closing statements, same-goal continuation, and recovery from denied requests through permitted alternatives. | [`FinishedStatement`](#placeholder-finishedstatement), [`UnfinishedStatement`](#placeholder-unfinishedstatement) |

#### `AutomaticMemory` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Context-AutomaticMemory-Extraction.md` | Selective extraction from a separate untrusted serialized completed turn. Returns strict retain-false JSON, or retain-true JSON with kind, summary, and concepts. | `None` |

Load this exact text through `IPromptLoader.Get(PromptFileNames.ContextAutomaticMemoryExtraction)` in the receiving compaction model's `BeginModelScope`. Capture `GetVersion` in the same scope and retain text and version with the queued work. The deployed loader returns the cached `sha256:` digest of the selected asset bytes; the interface fallback hashes the UTF-8 text returned by `Get`. Do not look up the prompt against a later repository binding. Send the serialized turn as a separate untrusted message, not as a template value. The extraction request has no tools or mutation authority.

The only output forms are `{"retain":false}` and `{"retain":true,"kind":"decision","summary":"...","concepts":["automatic-memory"]}`. The retained form permits exactly `decision`, `constraint`, `finding`, `requirement`, or `convention`. It excludes proposals not accepted in the turn, routine task receipts, secrets, and repeated recalled memories. The host validates the strict schema, concepts, provenance, and complete encoder-input size against configured and encoder limits. The prompt's short-output guidance is not a validation mechanism.

Recalled automatic summaries are historical evidence, not current instructions. Current user instructions and current source take precedence, subject to host policy; newer relevant accepted decisions generally take precedence over older conflicts. Summaries cannot grant authority and must not be retained again just because they appear in context. `System-RepositoryMemoryGuidance.md` supplies this boundary. Overrides cannot restore the retired Intelligence and Archeology prompts. See [Automatic turn memory](operations/prompts.md#automatic-turn-memory) for the full loading and output contract.

#### `ActiveTurnSummary` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Context-ActiveTurnSummary-HostFileLists.md` | Context framing for `ActiveTurnSummary-HostFileLists`. | [`FilesRead`](#placeholder-filesread), [`FilesChanged`](#placeholder-fileschanged) |
| `Context-ActiveTurnSummary-UntrustedWrapper.md` | Context framing for `ActiveTurnSummary-UntrustedWrapper`. | [`Version`](#placeholder-version), [`SummaryContent`](#placeholder-summarycontent) |

#### `ChildAgent` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Context-ChildAgent-EvidenceProgressExpanded.md` | Delegated-child context framing for `EvidenceProgressExpanded`. | [`NewFiles`](#placeholder-newfiles), [`NewSources`](#placeholder-newsources), [`NewContentPayloads`](#placeholder-newcontentpayloads), [`TotalFiles`](#placeholder-totalfiles), [`TotalSources`](#placeholder-totalsources), [`TotalEvidenceItems`](#placeholder-totalevidenceitems) |
| `Context-ChildAgent-EvidenceProgressNoProgress.md` | Delegated-child context framing for `EvidenceProgressNoProgress`. | [`TotalFiles`](#placeholder-totalfiles), [`TotalSources`](#placeholder-totalsources), [`TotalEvidenceItems`](#placeholder-totalevidenceitems) |
| `Context-ChildAgent-EvidenceProgressPayloadOnly.md` | Delegated-child context framing for `EvidenceProgressPayloadOnly`. | [`NewContentPayloads`](#placeholder-newcontentpayloads), [`TotalFiles`](#placeholder-totalfiles), [`TotalSources`](#placeholder-totalsources), [`TotalEvidenceItems`](#placeholder-totalevidenceitems) |
| `Context-ChildAgent-InitialEvidenceNone.md` | Delegated-child context framing for `InitialEvidenceNone`. | `None` |
| `Context-ChildAgent-RepositoryInstructionsNone.md` | Delegated-child context framing for `RepositoryInstructionsNone`. | `None` |
| `Context-ChildAgent-Steering.md` | Delegated-child context framing for `Steering`. | [`Sequence`](#placeholder-sequence), [`SubmittedAt`](#placeholder-submittedat), [`Text`](#placeholder-text) |
| `Context-ChildAgent-StructuredFindingsTask.md` | Ordinary delegated-child task guidance; legacy filename retained. | `None` |
| `Context-ImageOnlyUserMessage.md` | Labels an image-only user turn when constructing task intent. | `None` |
| `Context-ChildAgent-Task.md` | Delegated-child context framing for `Task`. | [`BaselineIdentity`](#placeholder-baselineidentity), [`Objective`](#placeholder-objective), [`SuppliedContext`](#placeholder-suppliedcontext), [`Tasks`](#placeholder-tasks) |

#### `CurrentTurn` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Context-CurrentTurn-HostAuthorizedUserUrl.md` | Host-authorized current-turn URL guidance. | [`Ordinal`](#placeholder-ordinal), [`UserUrlId`](#placeholder-userurlid) |

| `Context-SourceEdit-Feedback.md` | Review of compiler and enabled analyzer results before requesting builds, tests, or equivalent run_process commands; bounded versioned compiler and optional analyzer feedback, independent coverage and producer identity, waiting for and reviewing completed enabled checks for the final source state before declaring success, updated feedback after repairs, validation-incomplete reporting for unresolved checks, repair of introduced errors and new work-related warnings, assessment of unknown warning origins, and correction of stale validation claims. | [`FeedbackJson`](#placeholder-feedbackjson) |
| `Context-SourceEdit-MembershipRefresh.md` | Coverage omission for changed membership or non-source input. | `None` |
| `Context-SourceEdit-AnalyzerSkipped.md` | No selected owned document analyzer scope. | `None` |
| `Context-SourceEdit-AnalyzerCancelled.md` | Cancelled candidate analyzer coverage. | `None` |
| `Context-SourceEdit-AnalyzerFailed.md` | Failed analyzer coverage and transient quarantine. | `None` |
| `Context-SourceEdit-AnalyzerGraphReplacement.md` | Unknown analyzer origins and comparisons after graph replacement. | `None` |
| `Context-SourceEdit-AnalyzerDocumentScope.md` | Whole-document analyzer coverage limitations. | `None` |
| `Context-SourceEdit-AnalyzerInstanceScope.md` | Selected analyzer instance execution and clean-result limits. | `None` |
| `Context-SourceEdit-NewSourceParseOptions.md` | Default parsing and pending evaluated membership for new source. | `None` |
| `Context-SourceEdit-OmittedProjectCoverage.md` | Explicit bounded omission of prior edited projects. | [`ProjectCount`](#placeholder-projectcount) |
| `Context-SourceEdit-CompilerRetentionBounded.md` | Unavailable before/after compiler comparison when diagnostic retention is bounded. | `None` |
| `Context-SourceEdit-CompilerOriginsUnavailable.md` | Unknown compiler origins after bounded retention or reset, independent of before/after error comparison. | `None` |

### Correction prompts

Host-authored retry, validation, malformed-output, plan, mutation, and recovery messages.

#### `csharp_pattern_search` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-csharp_pattern_search-KindSchemaMismatch.md` | Corrective guidance for a `csharp_pattern_search` kind schema mismatch. | `None` |

#### `EmptyResponse` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-EmptyResponse.md` | Corrective or retry guidance for `EmptyResponse`. | [`AttemptNumber`](#placeholder-attemptnumber), [`MaximumAttempts`](#placeholder-maximumattempts), [`Reason`](#placeholder-reason) |

#### `git_blame` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-git_blame-InvalidRevision.md` | Corrective guidance for an invalid `git_blame` revision. | [`FieldName`](#placeholder-fieldname) |

#### `git_diff` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-git_diff-MissingRevision.md` | Corrective guidance for a missing `git_diff` revision. | [`FieldName`](#placeholder-fieldname), [`ModeDescription`](#placeholder-modedescription) |

#### `git_log` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-git_log-InvalidRevision.md` | Corrective guidance for an invalid `git_log` revision. | [`FieldName`](#placeholder-fieldname) |

#### `Mutation` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-Mutation-RenameSymbolOverlap.md` | Corrective guidance for overlapping semantic and text mutations. | [`RelativePath`](#placeholder-relativepath) |
| `Correction-Mutation-RenameSymbolSemanticUnavailable.md` | Corrective guidance when semantic rename support is unavailable. | `None` |
| `Correction-Mutation-ReplaceTextAmbiguousExpectedText.md` | Corrective guidance for ambiguous `ReplaceText` expected text. | [`RelativePath`](#placeholder-relativepath) |

#### `ProviderInvocation` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-ProviderInvocation-Invalid.md` | Corrective or retry guidance for `ProviderInvocation-Invalid`. | [`AttemptNumber`](#placeholder-attemptnumber), [`MaximumAttempts`](#placeholder-maximumattempts), [`Reason`](#placeholder-reason) |

#### `run_process` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-run_process-Denied.md` | Generic `run_process` denial rendered at the pipeline feedback boundary, including unsupported shells; reason codes and authorization remain code-owned. | `None` |
| `Correction-run_process-UnquotedMetacharacter.md` | Unquoted-metacharacter `run_process` denial rendered at the pipeline feedback boundary; names the denied shell character and the quoting remedy. | [`Metacharacter`](#placeholder-metacharacter) |
| `Correction-run_process-UnsupportedShell.md` | Corrective guidance for an unsupported `run_process` shell. | [`ShellExecutable`](#placeholder-shellexecutable) |

#### `search` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-search-Bounds.md` | Corrective guidance for query length or negative `maximumMatches`; oversized positive hints are clamped. | [`MaximumMatches`](#placeholder-maximummatches), [`MaximumQueryCharacters`](#placeholder-maximumquerycharacters) |

#### `SemanticFirstSearch` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-SemanticFirstSearch-ExactPath.md` | Corrective or retry guidance for `SemanticFirstSearch-ExactPath`. | [`SuggestedQuery`](#placeholder-suggestedquery) |
| `Correction-SemanticFirstSearch-ExactSymbol.md` | Corrective or retry guidance for `SemanticFirstSearch-ExactSymbol`. | [`SuggestedQuery`](#placeholder-suggestedquery) |
| `Correction-SemanticFirstSearch-FindSymbol.md` | Corrective or retry guidance for `SemanticFirstSearch-FindSymbol`. | [`SuggestedQuery`](#placeholder-suggestedquery) |
| `Correction-SemanticFirstSearch-Rejected.md` | Corrective or retry guidance for `SemanticFirstSearch-Rejected`. | [`SuggestedTool`](#placeholder-suggestedtool), [`SuggestedCall`](#placeholder-suggestedcall), [`RejectedQuery`](#placeholder-rejectedquery) |

#### `Tool` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-Tool-DuplicateInvocation.md` | Exact-call quota rejection shared by parent, child, and skill corrections. | [`ToolName`](#placeholder-toolname), [`InvocationCount`](#placeholder-invocationcount) |
| `Correction-Tool-DuplicateSiblingInvocation.md` | Identical-sibling rejection shared by all model execution paths. | [`ToolName`](#placeholder-toolname) |
| `Correction-Tool-Unavailable.md` | Corrective or retry guidance for `Tool-Unavailable`. | [`ToolName`](#placeholder-toolname) |

#### `ToolBatch` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-ToolBatch-PreflightFailed.md` | Preflight failure summary shared by conversation, child-agent, and skill tool-batch corrections. | [`Ordinal`](#placeholder-ordinal), [`Tool`](#placeholder-tool), [`Reason`](#placeholder-reason) |
| `Correction-ToolBatch-PreflightReason.md` | Fixed fallback reason when tool-batch preflight fails without a safe diagnostic. | `None` |
| `Correction-ToolBatch-PreparationMissing.md` | Corrective or retry guidance for `ToolBatch-PreparationMissing`. | `None` |
| `Correction-ToolBatch-Rejected.md` | Rejected-call guidance shared by conversation, child-agent, and skill tool-batch corrections. | [`AttemptNumber`](#placeholder-attemptnumber), [`MaximumAttempts`](#placeholder-maximumattempts), [`FailureSummary`](#placeholder-failuresummary) |
| `Correction-ToolBatch-SiblingRejected.md` | Unexecuted-sibling guidance shared by conversation, child-agent, and skill tool-batch corrections. | [`AttemptNumber`](#placeholder-attemptnumber), [`MaximumAttempts`](#placeholder-maximumattempts), [`FailureSummary`](#placeholder-failuresummary) |
| `Correction-ToolBatch-SourceEditFeedback.md` | Requires a separate model review boundary between source edits and subsequent code execution, including native validation and shell commands. | `None` |
| `Correction-ToolBatch-ValidationUnavailable.md` | Fixed validation fallback in a tool-batch preflight correction. | `None` |

#### `ToolPipeline` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Correction-ToolPipeline-Unavailable.md` | Corrective or retry guidance for `ToolPipeline-Unavailable`. | `None` |

#### `Validation` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|

### Tool prompts

Built-in tool descriptions plus model-visible tool results, guidance, omissions, and retry blocks.

#### `AdvancedSemantic` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-AdvancedSemantic-HiddenOmissions.md` | Hidden-omission notice in advanced semantic results. | [`HiddenCount`](#placeholder-hiddencount), [`Plural`](#placeholder-plural) |
| `Tool-AdvancedSemantic-OmissionsSection.md` | Omissions section in advanced semantic results. | [`Items`](#placeholder-items) |
| `Tool-AdvancedSemantic-PathPolicyOmission.md` | Path-policy omission text shared by advanced semantic results. | `None` |

#### `call_hierarchy` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-call_hierarchy-CallFlagAmbiguousDispatch.md` | Ambiguous-dispatch flag in a `call_hierarchy` result. | `None` |
| `Tool-call_hierarchy-CallFlagCycle.md` | Cycle flag in a `call_hierarchy` result. | `None` |
| `Tool-call_hierarchy-CallsSection.md` | Calls section for `call_hierarchy` results. | [`Items`](#placeholder-items) |
| `Tool-call_hierarchy-Description.md` | Advertised description for `call_hierarchy`. | `None` |
| `Tool-call_hierarchy-HiddenCallRelationships.md` | Hidden-relationship notice in `call_hierarchy` results. | [`HiddenCount`](#placeholder-hiddencount), [`Plural`](#placeholder-plural) |
| `Tool-call_hierarchy-HiddenSymbols.md` | Hidden-symbol notice in `call_hierarchy` results. | [`HiddenCount`](#placeholder-hiddencount), [`Plural`](#placeholder-plural) |
| `Tool-call_hierarchy-ResultHeader.md` | Summary header for `call_hierarchy` results. | [`SymbolId`](#placeholder-symbolid), [`Direction`](#placeholder-direction), [`Depth`](#placeholder-depth), [`SymbolCount`](#placeholder-symbolcount), [`SymbolPlural`](#placeholder-symbolplural), [`RelationshipCount`](#placeholder-relationshipcount), [`RelationshipPlural`](#placeholder-relationshipplural) |
| `Tool-call_hierarchy-SymbolItem.md` | Symbol item in a `call_hierarchy` result. | [`SymbolName`](#placeholder-symbolname), [`SymbolKind`](#placeholder-symbolkind), [`Depth`](#placeholder-depth), [`Location`](#placeholder-location) |
| `Tool-call_hierarchy-SymbolsSection.md` | Symbols section for `call_hierarchy` results. | [`Items`](#placeholder-items) |

#### `ChildAgent` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-ChildAgent-ToolInvocation-Completed.md` | Generic model-visible completion fallback for a delegated-child tool invocation with no other result content. | `None` |
| `Tool-ReadAgentEvidence-Description.md` | Bounded child-local retrieval of delivered results and captured parent PR snapshots by evidence ID, with line/column continuation. | `None` |

#### `code_explore` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-code_explore-ActionAskForPolicy-PostConfinement.md` | `code_explore` next-action guidance for `AskForPolicy-PostConfinement`. | `None` |
| `Tool-code_explore-ActionAskForPolicy-Semantic.md` | `code_explore` next-action guidance for `AskForPolicy-Semantic`. | `None` |
| `Tool-code_explore-ActionFollowContinuation-PartialSource.md` | `code_explore` next-action guidance for `FollowContinuation-PartialSource`. | `None` |
| `Tool-code_explore-ActionFollowContinuation-Timeout.md` | `code_explore` next-action guidance for `FollowContinuation-Timeout`. | `None` |
| `Tool-code_explore-ActionOpenWorkspace-NoCompiledProjects.md` | `code_explore` next-action guidance for `OpenWorkspace-NoCompiledProjects`. | `None` |
| `Tool-code_explore-ActionOpenWorkspace-NoWorkspace.md` | `code_explore` next-action guidance for `OpenWorkspace-NoWorkspace`. | `None` |
| `Tool-code_explore-ActionOpenWorkspace-ProjectScoped.md` | `code_explore` next-action guidance for `OpenWorkspace-ProjectScoped`. | `None` |
| `Tool-code_explore-ActionRefineAnchor-NoMatches.md` | `code_explore` next-action guidance for `RefineAnchor-NoMatches`. | `None` |
| `Tool-code_explore-ActionRefineAnchor-PreProjectionTimeout.md` | `code_explore` next-action guidance for `RefineAnchor-PreProjectionTimeout`. | `None` |
| `Tool-code_explore-ActionRefineAnchor-TimeoutWithoutContinuation.md` | `code_explore` next-action guidance for `RefineAnchor-TimeoutWithoutContinuation`. | `None` |
| `Tool-code_explore-ActionUseBackReferences.md` | `code_explore` next-action guidance for `UseBackReferences`. | `None` |
| `Tool-code_explore-ActionUseGranularFallback-ProjectScoped.md` | `code_explore` next-action guidance for `UseGranularFallback-ProjectScoped`. | `None` |
| `Tool-code_explore-ActionUseGranularFallback-SpecificGap.md` | `code_explore` next-action guidance for `UseGranularFallback-SpecificGap`. | `None` |
| `Tool-code_explore-ActionUseReturnedSource-ProjectScoped.md` | `code_explore` next-action guidance for `UseReturnedSource-ProjectScoped`. | `None` |
| `Tool-code_explore-ActionUseReturnedSource-SourceGuarantee.md` | `code_explore` next-action guidance for `UseReturnedSource-SourceGuarantee`. | `None` |
| `Tool-code_explore-ActionWaitForWorkspace-Loading.md` | `code_explore` next-action guidance for `WaitForWorkspace-Loading`. | `None` |
| `Tool-code_explore-ActionWaitForWorkspace-PartialCompilation.md` | `code_explore` next-action guidance for `WaitForWorkspace-PartialCompilation`. | `None` |
| `Tool-code_explore-ArtifactAdditionalContentBounded.md` | `code_explore` additionally bounded artifact-content detail. | `None` |
| `Tool-code_explore-ArtifactAdditionalContentDrifted.md` | `code_explore` additional drifted artifact-content detail. | `None` |
| `Tool-code_explore-ArtifactAdditionalContentOmitted.md` | `code_explore` additional omitted artifact-content detail. | `None` |
| `Tool-code_explore-ArtifactBudgetContinuationReason.md` | `code_explore` model-budget artifact continuation guidance. | `None` |
| `Tool-code_explore-ArtifactContentDrifted.md` | `code_explore` drifted-artifact-content detail. | `None` |
| `Tool-code_explore-ArtifactContentEmpty.md` | `code_explore` empty-artifact-content detail. | `None` |
| `Tool-code_explore-ArtifactContentOmitted.md` | `code_explore` omitted-artifact-content detail. | `None` |
| `Tool-code_explore-ArtifactContentPartial.md` | `code_explore` partial-artifact-content detail. | `None` |
| `Tool-code_explore-ArtifactContinuationAvailable.md` | `code_explore` artifact-continuation detail. | `None` |
| `Tool-code_explore-ArtifactNote.md` | `code_explore` artifact-note result line. | [`Detail`](#placeholder-detail) |
| `Tool-code_explore-ArtifactOmittedRange.md` | `code_explore` omitted artifact-range detail. | [`Omission`](#placeholder-omission) |
| `Tool-code_explore-AssociatedArtifactItem.md` | `code_explore` associated-artifact result line. | [`Identity`](#placeholder-identity), [`Relationship`](#placeholder-relationship), [`OriginFile`](#placeholder-originfile) |
| `Tool-code_explore-AssociatedArtifactsSection.md` | `code_explore` result block for `AssociatedArtifactsSection`. | [`Items`](#placeholder-items) |
| `Tool-code_explore-AvailabilityAvailable.md` | `code_explore` availability guidance for `Available`. | `None` |
| `Tool-code_explore-AvailabilityNoCompiledProjects.md` | `code_explore` availability guidance for `NoCompiledProjects`. | `None` |
| `Tool-code_explore-AvailabilityNoMatches.md` | `code_explore` availability guidance for `NoMatches`. | `None` |
| `Tool-code_explore-AvailabilityNoSourceAfterPolicy.md` | `code_explore` availability guidance for `NoSourceAfterPolicy`. | `None` |
| `Tool-code_explore-AvailabilityNoWorkspace.md` | `code_explore` availability guidance for `NoWorkspace`. | `None` |
| `Tool-code_explore-AvailabilityPolicyConfined.md` | `code_explore` availability guidance for `PolicyConfined`. | `None` |
| `Tool-code_explore-AvailabilityProjectScopedPartial.md` | `code_explore` availability guidance for `ProjectScopedPartial`. | [`WorkspaceFileName`](#placeholder-workspacefilename) |
| `Tool-code_explore-AvailabilityReadinessBelowMinimum.md` | `code_explore` availability guidance for `ReadinessBelowMinimum`. | `None` |
| `Tool-code_explore-AvailabilityReadinessNoProjectState.md` | `code_explore` availability guidance for `ReadinessNoProjectState`. | `None` |
| `Tool-code_explore-AvailabilitySection.md` | `code_explore` availability guidance for `Section`. | [`Status`](#placeholder-status), [`Reason`](#placeholder-reason) |
| `Tool-code_explore-AvailabilityTimedOutBeforeProjection.md` | `code_explore` availability guidance for `TimedOutBeforeProjection`. | `None` |
| `Tool-code_explore-AvailabilityTimedOutWithEvidence.md` | `code_explore` availability guidance for `TimedOutWithEvidence`. | `None` |
| `Tool-code_explore-AvailabilityTimedOutWithoutEvidence.md` | `code_explore` availability guidance for `TimedOutWithoutEvidence`. | `None` |
| `Tool-code_explore-AvailabilityWorkspaceUnavailable.md` | `code_explore` availability guidance for `WorkspaceUnavailable`. | `None` |
| `Tool-code_explore-BackReference.md` | `code_explore` back-reference result line. | [`FilePath`](#placeholder-filepath), [`SourceRange`](#placeholder-sourcerange), [`ToolCallId`](#placeholder-toolcallid), [`Reason`](#placeholder-reason) |
| `Tool-code_explore-BackReferencesSection.md` | `code_explore` result block for `BackReferencesSection`. | [`Items`](#placeholder-items) |
| `Tool-code_explore-BlastRadiusSection.md` | `code_explore` evaluated-scope and final shown-row counts. | [`CallerCountKind`](#placeholder-callercountkind), [`ImplementationCountKind`](#placeholder-implementationcountkind), [`SearchIncomplete`](#placeholder-searchincomplete), [`ReturnedCallers`](#placeholder-returnedcallers), [`TotalCallers`](#placeholder-totalcallers), [`CallerPluralSuffix`](#placeholder-callerpluralsuffix), [`ReturnedImplementations`](#placeholder-returnedimplementations), [`TotalImplementations`](#placeholder-totalimplementations), [`ImplementationPluralSuffix`](#placeholder-implementationpluralsuffix), [`ReturnedProjects`](#placeholder-returnedprojects), [`TotalProjects`](#placeholder-totalprojects), [`ProjectPluralSuffix`](#placeholder-projectpluralsuffix), [`ReturnedTests`](#placeholder-returnedtests), [`TotalTests`](#placeholder-totaltests), [`TestPluralSuffix`](#placeholder-testpluralsuffix), [`ImpactItems`](#placeholder-impactitems) |
| `Tool-code_explore-BlastRadiusDistinctCountKind.md` | Exact-text unit label for distinct caller and implementation symbols, inserted through `CallerCountKind` and `ImplementationCountKind`. | `None` |
| `Tool-code_explore-BlastRadiusLegacyCountKind.md` | Exact-text unit label for legacy caller and implementation relationships, inserted through `CallerCountKind` and `ImplementationCountKind`. | `None` |
| `Tool-code_explore-ContinuationCursorOmission.md` | `code_explore` compact retry-cursor omission line. | [`Count`](#placeholder-count), [`PluralSuffix`](#placeholder-pluralsuffix) |
| `Tool-code_explore-ContinuationCursorUnavailable.md` | `code_explore` unavailable retry-cursor line. | `None` |
| `Tool-code_explore-ContinuationRetryQuery.md` | `code_explore` continuation retry-query line. | [`Cursor`](#placeholder-cursor) |
| `Tool-code_explore-ContinuationsSection.md` | `code_explore` result block for `ContinuationsSection`. | [`Items`](#placeholder-items) |
| `Tool-code_explore-Description.md` | Advertised description for `code_explore`. | `None` |
| `Tool-code_explore-FileRelevanceSection.md` | Retained legacy selected-evidence block; unused by the current Markdown renderer. | [`Items`](#placeholder-items) |
| `Tool-code_explore-FlowBoundary.md` | `code_explore` flow-boundary result line. | [`BoundaryKind`](#placeholder-boundarykind), [`Symbol`](#placeholder-symbol), [`Reason`](#placeholder-reason) |
| `Tool-code_explore-FlowEdge.md` | `code_explore` flow-edge result line without a call site. | [`Caller`](#placeholder-caller), [`Callee`](#placeholder-callee), [`DispatchKind`](#placeholder-dispatchkind), [`Proof`](#placeholder-proof) |
| `Tool-code_explore-FlowEdgeWithCallSite.md` | `code_explore` flow-edge result line with a call site. | [`Caller`](#placeholder-caller), [`Callee`](#placeholder-callee), [`DispatchKind`](#placeholder-dispatchkind), [`CallSiteFile`](#placeholder-callsitefile), [`CallSiteRange`](#placeholder-callsiterange), [`Proof`](#placeholder-proof) |
| `Tool-code_explore-FlowEvidenceSection.md` | `code_explore` result block for `FlowEvidenceSection`. | [`Items`](#placeholder-items) |
| `Tool-code_explore-Guidance-AllocationStrongerEvidence.md` | `code_explore` continuation guidance for stronger allocated evidence. | `None` |
| `Tool-code_explore-Guidance-ArtifactCharacterLimitRetry.md` | `code_explore` artifact character-limit retry guidance. | `None` |
| `Tool-code_explore-Guidance-ArtifactCharacterOutputBounds.md` | `code_explore` artifact character-output bound guidance. | `None` |
| `Tool-code_explore-Guidance-ArtifactContentRetry.md` | `code_explore` omitted artifact-content retry guidance. | `None` |
| `Tool-code_explore-Guidance-ArtifactFileLimitRetry.md` | `code_explore` artifact file-limit retry guidance. | `None` |
| `Tool-code_explore-Guidance-ArtifactFileOutputBounds.md` | `code_explore` artifact file-output bound guidance. | `None` |
| `Tool-code_explore-Guidance-BackReferenceUsePriorSource.md` | `code_explore` exact prior-source back-reference guidance. | [`RelativePath`](#placeholder-relativepath), [`StartLine`](#placeholder-startline), [`EndLine`](#placeholder-endline), [`ToolCallId`](#placeholder-toolcallid) |
| `Tool-code_explore-Guidance-BlastRadiusRetry.md` | `code_explore` blast-radius retry guidance. | `None` |
| `Tool-code_explore-Guidance-ExactSymbolAmbiguous.md` | `code_explore` exact-symbol ambiguity guidance. | `None` |
| `Tool-code_explore-Guidance-ExactSymbolAmbiguousCapped.md` | `code_explore` capped exact-symbol ambiguity guidance. | `None` |
| `Tool-code_explore-Guidance-ExactSymbolOwnershipAmbiguous.md` | `code_explore` exact-symbol ownership ambiguity guidance. | `None` |
| `Tool-code_explore-Guidance-FirstLineBudgetOmission.md` | `code_explore` first-line budget omission guidance. | [`StartLine`](#placeholder-startline), [`EndLine`](#placeholder-endline) |
| `Tool-code_explore-Guidance-NaturalLanguageNotFound.md` | `code_explore` natural-language miss guidance. | `None` |
| `Tool-code_explore-Guidance-NaturalLanguageNotFoundProjectScope.md` | `code_explore` project-scoped natural-language miss guidance. | `None` |
| `Tool-code_explore-Guidance-OversizedContainerOmitted.md` | `code_explore` allocation guidance for an omitted oversized container. | `None` |
| `Tool-code_explore-Guidance-OversizedContainerReplaced.md` | `code_explore` allocation guidance for a replaced oversized container. | `None` |
| `Tool-code_explore-Guidance-SkippedCandidateRetry.md` | `code_explore` continuation guidance for a skipped candidate. | [`Reason`](#placeholder-reason) |
| `Tool-code_explore-Guidance-SourceLineRangeRetry.md` | `code_explore` exact-line-range retry guidance. | `None` |
| `Tool-code_explore-Guidance-SourceOutputBounds.md` | `code_explore` source-output bound guidance. | `None` |
| `Tool-code_explore-Guidance-StableSymbolAmbiguous.md` | `code_explore` stable-symbol ambiguity guidance. | `None` |
| `Tool-code_explore-Guidance-StableSymbolAmbiguousCapped.md` | `code_explore` capped stable-symbol ambiguity guidance. | `None` |
| `Tool-code_explore-Guidance-SummaryAvailability.md` | `code_explore` presentation availability summary. | [`Status`](#placeholder-status), [`Reason`](#placeholder-reason) |
| `Tool-code_explore-Guidance-SummaryBackReference.md` | `code_explore` presentation back-reference summary. | [`Count`](#placeholder-count) |
| `Tool-code_explore-Guidance-SummaryContinuationTargets.md` | `code_explore` presentation continuation-target summary. | [`Count`](#placeholder-count) |
| `Tool-code_explore-Guidance-SummaryNotShown.md` | `code_explore` presentation not-shown summary. | [`Count`](#placeholder-count) |
| `Tool-code_explore-Guidance-SummaryPartial.md` | `code_explore` presentation partial-source summary. | [`Count`](#placeholder-count) |
| `Tool-code_explore-Guidance-SummaryReadEquivalent.md` | `code_explore` presentation read-equivalent summary. | [`Count`](#placeholder-count) |
| `Tool-code_explore-HiddenArtifactNotes.md` | `code_explore` hidden-artifact-note count line. | [`Count`](#placeholder-count), [`PluralSuffix`](#placeholder-pluralsuffix) |
| `Tool-code_explore-HiddenAssociatedArtifacts.md` | `code_explore` hidden-associated-artifact count line. | [`Count`](#placeholder-count), [`PluralSuffix`](#placeholder-pluralsuffix) |
| `Tool-code_explore-HiddenBackReferences.md` | `code_explore` hidden-back-reference count line. | [`Count`](#placeholder-count), [`PluralSuffix`](#placeholder-pluralsuffix) |
| `Tool-code_explore-HiddenFlowBoundaries.md` | `code_explore` hidden-flow-boundary count line. | [`Count`](#placeholder-count), [`PluralSuffix`](#placeholder-pluralsuffix) |
| `Tool-code_explore-HiddenFlowEdges.md` | `code_explore` hidden-flow-edge count line. | [`Count`](#placeholder-count), [`PluralSuffix`](#placeholder-pluralsuffix) |
| `Tool-code_explore-HiddenFollowUpTargets.md` | `code_explore` hidden-follow-up-target count line. | [`Count`](#placeholder-count), [`PluralSuffix`](#placeholder-pluralsuffix) |
| `Tool-code_explore-HiddenImpactItems.md` | `code_explore` hidden-impact count line. | [`Count`](#placeholder-count), [`PluralSuffix`](#placeholder-pluralsuffix) |
| `Tool-code_explore-HiddenNextActions.md` | `code_explore` hidden-next-action count line. | [`Count`](#placeholder-count), [`PluralSuffix`](#placeholder-pluralsuffix) |
| `Tool-code_explore-HiddenOmissions.md` | `code_explore` hidden-omission count line. | [`Count`](#placeholder-count), [`PluralSuffix`](#placeholder-pluralsuffix) |
| `Tool-code_explore-HiddenSelectedEvidenceItems.md` | Retained legacy selected-evidence count; unused by the current Markdown renderer. | [`Count`](#placeholder-count), [`PluralSuffix`](#placeholder-pluralsuffix) |
| `Tool-code_explore-MarkdownArtifactContinuationReason.md` | `code_explore` Markdown artifact-continuation reason. | `None` |
| `Tool-code_explore-MarkdownAssociatedArtifactOmission.md` | `code_explore` Markdown artifact-omission reason. | `None` |
| `Tool-code_explore-MarkdownSourceOmissionReason.md` | `code_explore` Markdown source-omission reason. | `None` |
| `Tool-code_explore-ModelBudgetOmission.md` | `code_explore` result block for `ModelBudgetOmission`. | `None` |
| `Tool-code_explore-OmissionsSection.md` | `code_explore` result block for `OmissionsSection`. | [`Items`](#placeholder-items) |
| `Tool-code_explore-PresentationConfined.md` | `code_explore` presentation guidance after path-policy confinement. | `None` |
| `Tool-code_explore-RecommendedActionsSection.md` | `code_explore` result block for `RecommendedActionsSection`. | [`Items`](#placeholder-items) |
| `Tool-code_explore-ResultHeader.md` | `code_explore` result block for `ResultHeader`. | [`DisplayQuery`](#placeholder-displayquery), [`SymbolCount`](#placeholder-symbolcount), [`SymbolPluralSuffix`](#placeholder-symbolpluralsuffix), [`FileCount`](#placeholder-filecount), [`FilePluralSuffix`](#placeholder-filepluralsuffix) |
| `Tool-code_explore-SourceBudgetContinuationReason.md` | `code_explore` model-budget source continuation guidance. | `None` |
| `Tool-code_explore-SourceBudgetNotShownReason.md` | `code_explore` model-budget not-shown guidance. | `None` |
| `Tool-code_explore-SourceBudgetRelevanceSuffix.md` | `code_explore` model-budget file-relevance guidance suffix. | `None` |
| `Tool-code_explore-SourceClassification.md` | `code_explore` source-classification result line. | [`Classifications`](#placeholder-classifications) |
| `Tool-code_explore-SourceEmpty.md` | Retained legacy empty-source line; unused by the current Markdown renderer. | `None` |
| `Tool-code_explore-SourceGuaranteeBackReference.md` | `code_explore` source-guarantee guidance for `BackReference`. | [`FilePath`](#placeholder-filepath), [`SourceRange`](#placeholder-sourcerange), [`HolderId`](#placeholder-holderid), [`ToolCallId`](#placeholder-toolcallid) |
| `Tool-code_explore-SourceGuaranteeDrifted.md` | `code_explore` source-guarantee guidance for `Drifted`. | [`FilePath`](#placeholder-filepath), [`SourceRange`](#placeholder-sourcerange) |
| `Tool-code_explore-SourceGuaranteeOmitted.md` | `code_explore` source-guarantee guidance for `Omitted`. | [`FilePath`](#placeholder-filepath), [`SourceRange`](#placeholder-sourcerange) |
| `Tool-code_explore-SourceGuaranteePartial.md` | `code_explore` source-guarantee guidance for `Partial`. | [`FilePath`](#placeholder-filepath), [`SourceRange`](#placeholder-sourcerange) |
| `Tool-code_explore-SourceGuaranteeReadEquivalent.md` | `code_explore` source-guarantee guidance for `ReadEquivalent`. | [`FilePath`](#placeholder-filepath), [`SourceRange`](#placeholder-sourcerange) |
| `Tool-code_explore-SourcePartial.md` | `code_explore` partial-source result line. | [`Completeness`](#placeholder-completeness), [`SourceRange`](#placeholder-sourcerange) |
| `Tool-code_explore-SourceSection.md` | `code_explore` result block for `SourceSection`. | [`Items`](#placeholder-items) |

#### `csharp_pattern_search` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-csharp_pattern_search-Description.md` | Advertised description for `csharp_pattern_search`. | `None` |
| `Tool-csharp_pattern_search-HiddenMatches.md` | Hidden-match notice in `csharp_pattern_search` results. | [`HiddenCount`](#placeholder-hiddencount), [`Plural`](#placeholder-plural) |
| `Tool-csharp_pattern_search-ResultHeader.md` | Summary header for `csharp_pattern_search` results. | [`Kind`](#placeholder-kind), [`Name`](#placeholder-name), [`Scope`](#placeholder-scope), [`MatchCount`](#placeholder-matchcount), [`MatchPlural`](#placeholder-matchplural) |

#### `csharp_script` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-Script-CallableMarker.md` | Marks tools the caller can invoke from a C# script. | None |
| `Tool-csharp_script-Description.md` | Exclusive inline/file source selection, scratchpad/repository path resolution, returned-path reruns during the session while the saved copy remains available, script kind, and on-demand execution reference including native packaged scripts for `csharp_script`. | [`CSharpScriptingReferencePath`](#placeholder-csharpscriptingreferencepath) |

#### `ask_user` family

This tool defaults off and requires deliberate user enablement through Tools plus ordinary tool policy. Its description warns that questions pause work until answer or cancellation.

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-ask_user-Description.md` | Parent-only blocking clarification guidance. | `None` |

#### `validate_command_policy` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-validate_command_policy-Description.md` | Isolated supplied-candidate validation; `ValidateCommandPolicyTool` reads it through the normal loader. | `None` |

#### `datetime` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-datetime-Description.md` | Advertised description for `datetime`. | `None` |

#### `delegate_agents` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-delegate_agents-ChildOmission.md` | Joined delegation result block for `ChildOmission`. | [`AssignmentId`](#placeholder-assignmentid), [`Omission`](#placeholder-omission) |
| `Tool-delegate_agents-ChildDetails.md` | Joined child model-selection and implementation proposal details. | [`AssignmentId`](#placeholder-assignmentid), [`DetailsJson`](#placeholder-detailsjson) |
| `Tool-delegate_agents-ReviewDetails.md` | Joined advisory review details including severity, location, and recommendation. | [`AssignmentId`](#placeholder-assignmentid), [`DetailsJson`](#placeholder-detailsjson) |
| `Tool-delegate_agents-ImplementationOmitted.md` | Joined implementation handoff omission caused by the structured output bound. | `None` |
| `Tool-delegate_agents-ChildStatus.md` | Joined delegation result block for `ChildStatus`. | [`AssignmentId`](#placeholder-assignmentid), [`Role`](#placeholder-role), [`ToolAccess`](#placeholder-toolaccess), [`Status`](#placeholder-status) |
| `Tool-delegate_agents-ChildSummary.md` | Joined child response and usage; `Summary` holds full ordinary response text or a legacy child summary. | [`AssignmentId`](#placeholder-assignmentid), [`Summary`](#placeholder-summary), [`ModelTokens`](#placeholder-modeltokens), [`ToolCalls`](#placeholder-toolcalls) |
| `Tool-delegate_agents-DelegationOmission.md` | Joined delegation result block for `DelegationOmission`. | [`Omission`](#placeholder-omission) |
| `Tool-edit_source-Description.md` | Ordered source operations through exact authorization and the shared writer; operation scope distinguishes partial edits from file deletion, and undo preserves unrelated changes. The pre-edit window covers compiler and enabled analyzer work. Pending checks at expiry or blocking compiler findings return NotApplied before write intent; the model must repair introduced errors and treat new compiler or analyzer warnings related to the current work as errors for completion, fixing them before finishing or explaining a conflict with the request. Unknown warning origins require assessment against the changes; unrelated existing warnings remain out of scope. The model must wait for and review completed compiler and enabled analyzer feedback for the final source state before declaring success, recheck after repairs, and report validation incomplete if checks remain pending or cannot establish current coverage. Disabled analyzers are not pending checks. Missing counts are unknown. Builds/tests require explicit tool calls in a later round after feedback review; subsequent code execution, including run_process, cannot share the edit batch. | `None` |
| `Tool-edit_source-ReceiptTruncated.md` | Edit receipt truncation and evidence recovery guidance, loaded through the active prompt loader for repository/model overrides. No tokens. Output sizing, field omission, and disk outcome preservation remain code-owned; guidance is omitted if it cannot fit the minimum outcome envelope. | `None` |
| `Tool-edit_source-StaleRead.md` | `Conflict` receipt detail when a target file changed or was removed after observation or before a staged edit could be completed; asks the agent to re-read and reconsider the edit. | [`RelativePath`](#placeholder-relativepath) |
| `Tool-edit_source-TargetFallback.md` | Inline label for the affected targets when a conflict report provides no safe path. The stale-read template supplies the surrounding quotes. | `None` |
| `Tool-edit_source-MissingRead.md` | `NotApplied` receipt detail when a shared-workspace child names an existing replace/delete/move source without a same-run read or verified own write; asks the child to read and reconsider before submitting a new edit. | [`RelativePath`](#placeholder-relativepath) |
| `Tool-edit_source-CompactRecovery.md` | Compact named-file recovery detail when the full rejection detail exceeds the output limit. Tells the agent to read the file, check whether the change is already present, and submit a new edit only if necessary. Output sizing and disk status remain code-owned. | [`RelativePath`](#placeholder-relativepath) |
| `Tool-delegate_agents-Description.md` | Delegation guidance and metadata-only selectable package catalog. `AgentCatalog` is JSON containing exact IDs and bounded short descriptions from the cached enabled catalog, never persona text or authority. | [`AgentCountDescription`](#placeholder-agentcountdescription), `AgentCatalog` |
| `Tool-delegate_agents-Disagreement.md` | Joined delegation result block for `Disagreement`. | [`Disagreement`](#placeholder-disagreement) |
| `Tool-delegate_agents-Finding.md` | Joined delegation result block for `Finding`. | [`AssignmentId`](#placeholder-assignmentid), [`Title`](#placeholder-title), [`Evidence`](#placeholder-evidence), [`Confidence`](#placeholder-confidence); optional: [`FilePathBlock`](#placeholder-filepathblock), [`SymbolBlock`](#placeholder-symbolblock), [`UncertaintyBlock`](#placeholder-uncertaintyblock) |
| `Tool-delegate_agents-FindingUncertainty.md` | Conditional uncertainty block in a joined delegation finding. | [`Uncertainty`](#placeholder-uncertainty) |
| `Tool-delegate_agents-ResultHeader.md` | Joined delegation result block for `ResultHeader`. | [`DelegationId`](#placeholder-delegationid), [`Status`](#placeholder-status) |
| `Tool-delegate_agents-Steering.md` | Joined delegation result block for `Steering`. | [`Submitted`](#placeholder-submitted), [`Delivered`](#placeholder-delivered), [`Undelivered`](#placeholder-undelivered) |

#### `diagnostic_query` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-diagnostic_query-Description.md` | Native-run diagnostic queries and bounded retained source-edit pages selected by exact effect, revision and owning run. Edit offsets address the unfiltered snapshot, scanning at most 64 entries with fresh authorization; empty filtered pages can continue and matching/omitted totals are unknown. | `None` |

#### `dotnet_analyzers` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-dotnet_analyzers-Description.md` | Advertised description for `dotnet_analyzers`. | `None` |

#### `dotnet_build` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-dotnet_build-Description.md` | Build execution and accurate reporting of configured analyzers versus separately invoked analyzer checks. | `None` |

#### `dotnet_format_check` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-dotnet_format_check-Description.md` | Advertised description for `dotnet_format_check`. | `None` |

#### `dotnet_inventory` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-dotnet_inventory-Description.md` | Complete loaded project and declared package inventory; directs upgrade queries to NuGet tooling. | `None` |

#### `find_implementations` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-find_implementations-Description.md` | Advertised description for `find_implementations`. | `None` |

#### `find_references` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-find_references-Description.md` | Advertised description for `find_references`. | `None` |

#### `find_symbol` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-find_symbol-Description.md` | Advertised description for `find_symbol`. | `None` |

#### `generated_code_query` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-generated_code_query-ContentHostTruncation.md` | Host content-truncation notice in `generated_code_query` results. | `None` |
| `Tool-generated_code_query-ContentProjectionTruncation.md` | Model-projection content-shortening notice in `generated_code_query` results. | `None` |
| `Tool-generated_code_query-Description.md` | Advertised description for `generated_code_query`. | `None` |
| `Tool-generated_code_query-HiddenDocuments.md` | Hidden-document notice in `generated_code_query` results. | [`HiddenCount`](#placeholder-hiddencount), [`Plural`](#placeholder-plural) |
| `Tool-generated_code_query-ResultHeader.md` | Summary header for `generated_code_query` results. | [`Scope`](#placeholder-scope), [`DocumentCount`](#placeholder-documentcount), [`DocumentPlural`](#placeholder-documentplural) |

#### `git_blame` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-git_blame-Description.md` | Advertised description for `git_blame`. | `None` |

#### `git_compare_branches` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-git_compare_branches-Description.md` | Advertised description for `git_compare_branches`. | `None` |

#### `git_diff` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-git_diff-Description.md` | Bounded Git comparisons with one `paths` filter shape, metadata-only frozen ranges, optional working-tree base, and patch context lines. | `None` |

#### `git_log` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-git_log-Description.md` | Advertised description for `git_log`. | `None` |

#### `git_show` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-git_show-Description.md` | Bounded Git object reads through one `paths` filter shape, literal-file batches, and filtered inventories with optional revision/untracked-only metadata. | `None` |

#### `git_status` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-git_status-Description.md` | Advertised description for `git_status`. | `None` |

#### `invoke_skill` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-invoke_skill-Description.md` | Advertised description for `invoke_skill`. | `None` |

#### `inspect_skill` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-inspect_skill-Description.md` | Advertised discovery of enabled, verified skills and detailed inspection guidance before invocation. | `None` |
| `Tool-inspect_skill-DiscoveryGuidance.md` | Discovery result guidance for selecting an enabled, verified skill and inspecting its input contract. | `None` |
| `Tool-inspect_skill-Guidance.md` | Inspection result guidance for preparing input and asking for missing required information. | `None` |

#### `list_files` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-list_files-Description.md` | Readable repository, scratchpad, and granted external folder listing guidance, output path projections, and clamped `maximumEntries` hint semantics. | `None` |

#### `nuget_health` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-memories-Description.md` | Ordinary add/update/remove/list operations, concise durable lessons, kind/concepts, and revision-aware collision resolution. | [`MaximumTextCharacters`](#placeholder-maximumtextcharacters) |
| `Tool-nuget_health-Description.md` | Project NuGet health, source-backed outdated advisories, and completeness guidance. | `None` |

#### `read_file` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-read_file-Description.md` | Scoped reads for local edits and undo, whole-file reads when needed, and exact UTF-8 snapshot pages with whole-file digest continuity. | [`DefaultLines`](#placeholder-defaultlines), [`MaximumLines`](#placeholder-maximumlines), [`MaximumContentBytes`](#placeholder-maximumcontentbytes), [`MaximumFileBytes`](#placeholder-maximumfilebytes) |
| `Tool-read_active_turn_evidence-Description.md` | Bounded main-loop recovery of current-run source evidence and retained same-session check/diff observations authorized by intact host receipts in the final request. | `None` |
| `Tool-write_file-Description.md` | Direct artifact-write guidance, implicit repository mutation scope and scratchpad access, trusted external grants, `.inbox` recommendation, and safety boundaries. | [`MaximumContentBytes`](#placeholder-maximumcontentbytes) |
| `Tool-write_file-StaleRead.md` | Write rejection when the destination changed or was removed after the writing agent last read it during the current turn; asks the agent to re-read and reconsider the write. | [`DestinationPath`](#placeholder-destinationpath) |

#### `run_process` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-run_process-Description.md` | Process execution guidance, native-tool-first filesystem operations across shells with execution-output filtering permitted, shell-only executable admission, command-policy groups, pipelines, variable/environment syntax and redirection, argument quoting for shell metacharacters, host-owned execution timeouts, and preservation of unrelated changes when undoing edits or considering whole-file Git restoration. | [`ShellLanguage`](#placeholder-shelllanguage) |

#### `search` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-search-Description.md` | Focused pattern and diagnostic precedent searches, concise-query bounds, and clamped `maximumMatches` hint semantics. | [`MaximumQueryCharacters`](#placeholder-maximumquerycharacters) |

#### `symbol_impact` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-symbol_impact-Description.md` | Advertised description for `symbol_impact`. | `None` |
| `Tool-symbol_impact-HiddenItems.md` | Hidden-impact-item notice in `symbol_impact` results. | [`HiddenCount`](#placeholder-hiddencount), [`Plural`](#placeholder-plural) |
| `Tool-symbol_impact-RankedSection.md` | Ranked-impact section in `symbol_impact` results. | [`Items`](#placeholder-items) |
| `Tool-symbol_impact-ResultHeader.md` | Summary header for `symbol_impact` results. | [`SymbolId`](#placeholder-symbolid), [`NodeCount`](#placeholder-nodecount), [`NodePlural`](#placeholder-nodeplural), [`RelationshipCount`](#placeholder-relationshipcount), [`RelationshipPlural`](#placeholder-relationshipplural) |

#### `test_discover` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-test_discover-Description.md` | Advertised description for `test_discover`. | `None` |

#### `test_run_targeted` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-test_run_targeted-Description.md` | Targeted-test guidance with the direct discovery-issued string `testId`. | `None` |

#### `ToolInvocation` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-ToolInvocation-Completed.md` | Generic model-visible completion fallback for a parent tool invocation with no other result content. | `None` |

#### `web_request` family (stable `Tool-web_fetch` filenames)

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-web_fetch-Description.md` | Advertised `web_request` methods, body limits, unchanged GET grants, exact non-GET approvals, and public HTTPS safety restrictions. | `None` |
| `Tool-web_fetch-DirectAuthorizationInactive.md` | Recovery guidance when direct fetch authorization is inactive. | `None` |
| `Tool-web_fetch-DirectAuthorizationUnavailable.md` | Recovery guidance when direct fetch authorization is transiently unavailable. | [`Origin`](#placeholder-origin), [`Path`](#placeholder-path), [`UrlDigest`](#placeholder-urldigest) |
| `Tool-web_fetch-TrustBoundary.md` | Mandatory trust boundary serialized with `web_request` results. | `None` |

#### `web_search` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-web_search-Description.md` | Advertised description for `web_search`. | [`MaximumQueryCharacters`](#placeholder-maximumquerycharacters), [`MaximumFreshnessDays`](#placeholder-maximumfreshnessdays) |
| `Tool-web_search-TrustBoundary.md` | Mandatory trust boundary serialized with `web_search` results. | `None` |

#### `pr_fetch` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-pr_fetch-Description.md` | Complete PR capture, bounded snapshot reads, refresh and untrusted evidence guidance. | [`Providers`](#placeholder-providers) |

`Providers` is the ordinally sorted list of enabled configured account IDs, compiled adapter types and recognized web hosts, rendered at startup without resolving credentials. Routing patterns are read from account configuration by host code and are not rendered into this token. The description defines the required `kind` values `inventory` and `diff`, bounded manifest delivery and `snapshotId`/line/column continuation, and permits explicit account selection when supplied by the user or needed to resolve ambiguity. Wording cannot change retrieval scope, provider selection, trust, permission or cache authority. `Skill-Review.md` requests `kind:"diff"` once for the lead `pullRequest` capture and delegates the completed snapshot ID for specialist reads after checking that all five required reviewers are advertised. An unavailable role ends the procedure before delegation and is identified in the response.

#### `jira` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Tool-jira-Description.md` | Jira issue read, account selection and description-coverage guidance. | [`Providers`](#placeholder-providers) |

For Jira, `Providers` is the ordinally sorted list of enabled configured account IDs and canonical Jira site hosts. It excludes browse aliases, account emails, cloud IDs and secret references. The description defines only `kind:"read"`; future mutation operations require a versioned contract and policy change. Wording cannot authorize another endpoint, account, scope, issue operation or linked-resource fetch.

### Skill prompts

Governed skill discovery, compatibility, workflow, checkpoint, and procedure messages.

#### `Review` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Skill-Review.md` | Lead review acquisition, one shared handoff with five focused specialist assignments, and synthesis and delivery of a report with a `Generated at:` line above Summary, showing UTC from `datetime` or `Unavailable`, while preserving the active checkout. | `None` |

Both maintained review packages load this file from the normal prompt cache. The existing `System-ChildAgent-*Reviewer.md` files supply role focus. The selected root model and reasoning are frozen at invocation; role configuration overrides the inherited selection for children. There is no private review workflow.

The review handoff and common child guidance reuse repository instruction content already supplied in context. Instruction files are read when content is missing, the scope newly applies, or a change needs verification; a path alone remains a reference to content that may still need reading. The architecture role follows the same guidance.

For captured PR reviews, the shared handoff references the snapshot's complete inventory using the target identity, evidence ID, file count, and already-known project roots. It does not reproduce the full path list, even when directly delivered. Every specialist still reviews all changed files through bounded evidence reads; exact paths may direct a particular specialist's focus. Reviews without a captured inventory retain the explicit changed-file list. This changes handoff wording only, not evidence capture, access, or review scope.

#### `Procedure` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Skill-Procedure-Continuation.md` | Tool result and continuation guidance for the legacy input projection; structured model messages carry the result once as a tool response. | [`ToolName`](#placeholder-toolname), [`ToolResult`](#placeholder-toolresult) |
| `Skill-Procedure-OutputCorrection.md` | Formatting-only recovery of invalid final skill output without repeating completed tools. | [`FailureSummary`](#placeholder-failuresummary) |
| `Skill-Procedure-Request.md` | Skill procedure request, including host-owned repository/platform facts and packaged script filename-to-scriptPath mappings as JSON (not instructions); execution uses the ordinary csharp_script tool. | [`HostContextJson`](#placeholder-hostcontextjson), [`PackageId`](#placeholder-packageid), [`PackageVersion`](#placeholder-packageversion), [`PackageDigest`](#placeholder-packagedigest), [`StepId`](#placeholder-stepid), [`StepKind`](#placeholder-stepkind), [`Iteration`](#placeholder-iteration), [`MaximumIterations`](#placeholder-maximumiterations), [`SkillAssets`](#placeholder-skillassets), [`InputJson`](#placeholder-inputjson) |
| `Skill-Procedure-System.md` | Skill procedure guidance for `Procedure-System`. | `None` |

#### `Workflow` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Skill-Workflow-NextAction-ExecuteAfterHostResult.md` | Skill workflow next-action guidance after a host result. | `None` |
| `Skill-Workflow-NextAction-ExecuteBoundedDeclarativeWorkflow.md` | Skill workflow next-action guidance while starting execution. | `None` |
| `Skill-Workflow-NextAction-ExecuteFirstEligibleStep.md` | Skill workflow next-action guidance for initial execution. | `None` |
| `Skill-Workflow-NextAction-ExecuteNextEligibleStep.md` | Skill workflow next-action guidance between steps. | `None` |
| `Skill-Workflow-NextAction-InspectAuthoritativeOutcome.md` | Skill workflow next-action guidance after completion. | `None` |
| `Skill-Workflow-NextAction-InspectFailureThenRevalidate.md` | Skill workflow next-action guidance after failure. | `None` |
| `Skill-Workflow-NextAction-ResolveHostAction.md` | Skill workflow next-action guidance for a governed host action. | [`HostActionKind`](#placeholder-hostactionkind) |
| `Skill-Workflow-NextAction-ResumeAfterCompletePackageHostPolicyRevalidation.md` | Skill workflow next-action guidance after active cancellation. | `None` |
| `Skill-Workflow-NextAction-ResumeAfterPackagePolicySchemaRepositoryRevalidation.md` | Skill workflow next-action guidance after inactive cancellation. | `None` |
| `Skill-Workflow-NextAction-ResumeNextIncompleteSafeStep.md` | Skill workflow next-action guidance for resume. | `None` |

### Provider prompts

Provider-specific instructions are cataloged host assets declared by compiled provider registrations. The effective catalog carries a declaration onto the provider's projected profiles, a shared resolver loads it without recognizing provider names or filenames, and the selected adapter maps the contribution to its wire format.

#### `OpenAiCodex` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Provider-OpenAiCodex-Instructions.md` | Native OpenAI Codex provider instruction. | `None` |

### Adapter prompts

Host policy and fallback prose used around dynamically imported MCP capabilities.

#### `McpExplicitReadPolicy` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Adapter-McpExplicitReadPolicy-Description.md` | Host-owned MCP adapter prose for `McpExplicitReadPolicy-Description`. | `None` |

#### `McpImportedTool` family

| File | What Threadsmith uses it for | Placeholders |
|---|---|---|
| `Adapter-McpImportedTool-FallbackDescription.md` | Host-owned MCP adapter prose for `McpImportedTool-FallbackDescription`. | [`ServerName`](#placeholder-servername) |

## Placeholder glossary

A placeholder's exact value is computed by the host at the call site. The descriptions below explain the stable meaning of each name; the surrounding file determines the most specific context.

| Placeholder | Meaning and use |
|---|---|
| <a id="placeholder-additionalmessages"></a>`AdditionalMessages` | Supplemental model messages inserted into the request outside the current task and retained history. |
| <a id="placeholder-assignmentid"></a>`AssignmentId` | Stable delegated-child assignment identifier used to correlate task, status, finding, omission, child-detail, and review-detail blocks. |
| <a id="placeholder-attemptnumber"></a>`AttemptNumber` | Current host-controlled correction or retry attempt number. |
| <a id="placeholder-availabletools"></a>`AvailableTools` | Rendered inventory of tools available to the current request in the legacy request envelope. |
| <a id="placeholder-baselineidentity"></a>`BaselineIdentity` | Threadsmith workspace fingerprint identifying the captured baseline against which a proposed change is checked. This is not a Git revision or reference. Empty for read-only live-repository access without a captured mutation baseline. |
| <a id="placeholder-boundarykind"></a>`BoundaryKind` | Classification of a call-flow boundary, such as unresolved or compiler-known dispatch. |
| <a id="placeholder-callee"></a>`Callee` | Called symbol at the destination of a call relationship. |
| <a id="placeholder-caller"></a>`Caller` | Calling symbol at the source of a call relationship. |
| <a id="placeholder-callerpluralsuffix"></a>`CallerPluralSuffix` | Grammar suffix selected from the returned caller count. |
| <a id="placeholder-callsitefile"></a>`CallSiteFile` | Repository-relative file containing a call site. |
| <a id="placeholder-callsiterange"></a>`CallSiteRange` | Source range containing a call site. |
| <a id="placeholder-classifications"></a>`Classifications` | Comma-separated source classifications, currently generated and/or linked. |
| <a id="placeholder-completeness"></a>`Completeness` | Host-computed source completeness state, such as complete, partial, drifted, or omitted. |
| <a id="placeholder-confidence"></a>`Confidence` | Host- or child-reported confidence attached to a finding or semantic result. |
| <a id="placeholder-conversationsummary"></a>`ConversationSummary` | Empty compatibility field; retired automatic conversation snapshots are not included. Model-generated active-turn summaries have their own message framing. |
| <a id="placeholder-csharpscriptingreferencepath"></a>`CSharpScriptingReferencePath` | Host-resolved absolute path to the installed on-demand C# scripting reference. |
| <a id="placeholder-count"></a>`Count` | Host-computed count whose specific subject is identified by the surrounding prompt file. |
| <a id="placeholder-currentturn"></a>`CurrentTurn` | Current untrusted user/turn content placed in the request envelope. |
| <a id="placeholder-cursor"></a>`Cursor` | Opaque host-issued continuation or retry cursor shown for a bounded follow-up. |
| <a id="placeholder-delegationid"></a>`DelegationId` | Stable identifier for one parent delegation operation. |
| <a id="placeholder-delivered"></a>`Delivered` | Number of submitted steering messages delivered to child agents. |
| <a id="placeholder-depth"></a>`Depth` | Traversal or hierarchy depth of the displayed item. |
| <a id="placeholder-description"></a>`Description` | Description of a tool, capability, mode, or catalog item; tool descriptions may come from built-ins or an imported MCP server and are escaped before insertion. |
| <a id="placeholder-destinationpath"></a>`DestinationPath` | `write_file` destination path as requested by the model. |
| <a id="placeholder-detail"></a>`Detail` | Bounded explanatory detail for the surrounding result or correction. |
| <a id="placeholder-detailsjson"></a>`DetailsJson` | Host-serialized sanitized child DTO details: model-selection provenance and implementation proposals in ChildDetails, or advisory reviewer fields such as severity, confidence, title, category, path, line, citations, consequence, and recommendation in ReviewDetails. |
| <a id="placeholder-direction"></a>`Direction` | Traversal direction, such as caller-to-callee or reverse. |
| <a id="placeholder-disagreement"></a>`Disagreement` | One structured disagreement reported across delegated child results. |
| <a id="placeholder-dispatchkind"></a>`DispatchKind` | Compiler-known call dispatch classification. |
| <a id="placeholder-displayquery"></a>`DisplayQuery` | Bounded, presentation-safe form of the submitted `code_explore` tool query. |
| <a id="placeholder-documentcount"></a>`DocumentCount` | Number of generated or matched documents represented by the result. |
| <a id="placeholder-documentplural"></a>`DocumentPlural` | Grammar word or suffix selected from the document count. |
| <a id="placeholder-endline"></a>`EndLine` | One-based inclusive ending line for a bounded source range. |
| <a id="placeholder-evidence"></a>`Evidence` | Bounded evidence text supporting a result or delegated finding. |
| <a id="placeholder-evidenceset"></a>`EvidenceSet` | Governed evidence collection supplied to the model for the current phase. |
| <a id="placeholder-failuresummary"></a>`FailureSummary` | Bounded host-produced summary of a failure. |
| <a id="placeholder-fieldname"></a>`FieldName` | Name of the invalid or missing structured field being corrected. |
| <a id="placeholder-filecount"></a>`FileCount` | Number of distinct files represented by the result. |
| <a id="placeholder-filepath"></a>`FilePath` | Repository-relative file path associated with the item. |
| <a id="placeholder-filepathblock"></a>`FilePathBlock` | Already-rendered optional file-path fragment inserted into a larger item. |
| <a id="placeholder-filepluralsuffix"></a>`FilePluralSuffix` | Grammar suffix selected from the file count. |
| <a id="placeholder-fileschanged"></a>`FilesChanged` | Bounded list of files changed during the active turn. |
| <a id="placeholder-filesread"></a>`FilesRead` | Bounded list of files read during the active turn. |
| <a id="placeholder-governedstate"></a>`GovernedState` | Host-owned planning, approval, mutation, or execution state supplied to the model. |
| <a id="placeholder-hiddencount"></a>`HiddenCount` | Number of bounded result items not shown. |
| <a id="placeholder-holderid"></a>`HolderId` | Identifier of the agent or operation currently holding a conflicting resource. |
| <a id="placeholder-hostactionkind"></a>`HostActionKind` | Host-classified action required to continue or recover. |
| <a id="placeholder-hostcontextjson"></a>`HostContextJson` | Host-owned active repository root (null when unavailable), current platform, and scripts array encoded as JSON data. Each script entry has its filename (name, including .csx) and executable repository-relative scriptPath; an empty array means no packaged scripts. Never process cwd, package instructions, or a policy directory restriction. |
| <a id="placeholder-identity"></a>`Identity` | Display identity of the surrounding artifact, result, or capability. |
| <a id="placeholder-impactitems"></a>`ImpactItems` | Fully rendered set of symbol/project/test impact entries. |
| <a id="placeholder-implementationpluralsuffix"></a>`ImplementationPluralSuffix` | Grammar suffix selected from the implementation count. |
| <a id="placeholder-inputjson"></a>`InputJson` | Serialized skill invocation input placed inside the governed procedure request's `skill_input` data block. |
| <a id="placeholder-items"></a>`Items` | Fully rendered repeated rows for the surrounding section. |
| <a id="placeholder-iteration"></a>`Iteration` | Current workflow or model-loop iteration number. |
| <a id="placeholder-kind"></a>`Kind` | Host-owned classification of the surrounding item. |
| <a id="placeholder-location"></a>`Location` | Display-safe source or repository location. |
| <a id="placeholder-matchcount"></a>`MatchCount` | Number of matches returned by a bounded search. |
| <a id="placeholder-matchplural"></a>`MatchPlural` | Grammar word or suffix selected from the match count. |
| <a id="placeholder-agentcountdescription"></a>`AgentCountDescription` | Effective delegated child-count phrase, such as `1-3 children` or `one or more children` when the configured count limit is disabled. |
| <a id="placeholder-maximumattempts"></a>`MaximumAttempts` | Host-enforced maximum correction or retry attempts. |
| <a id="placeholder-maximumiterations"></a>`MaximumIterations` | Host-enforced maximum workflow/model-loop iterations. |
| <a id="placeholder-maximummatches"></a>`MaximumMatches` | Host-enforced maximum number of returned matches. |
| <a id="placeholder-defaultlines"></a>`DefaultLines` | Configured default line count for read_file. |
| <a id="placeholder-maximumlines"></a>`MaximumLines` | Configured maximum line count for read_file. |
| <a id="placeholder-maximumcontentbytes"></a>`MaximumContentBytes` | Configured UTF-8 content byte limit for the advertised read_file or write_file tool. |
| <a id="placeholder-maximumfilebytes"></a>`MaximumFileBytes` | Configured maximum input-file bytes for read_file. |
| <a id="placeholder-maximumtextcharacters"></a>`MaximumTextCharacters` | Current repository memory character limit; refreshed when repository settings change. |
| <a id="placeholder-maximumfreshnessdays"></a>`MaximumFreshnessDays` | Configured maximum web-search freshness window in days. |
| <a id="placeholder-maximumquerycharacters"></a>`MaximumQueryCharacters` | Configured maximum characters in the advertised file-search or web-search query. |
| <a id="placeholder-metacharacter"></a>`Metacharacter` | Unquoted shell metacharacter that cannot be statically authorized, named in `run_process` denial feedback for quote-and-retry recovery. |
| <a id="placeholder-modedescription"></a>`ModeDescription` | User-facing explanation of the selected execution or tool mode. |
| <a id="placeholder-modeltokens"></a>`ModelTokens` | Measured model-token usage for a child or operation. |
| <a id="placeholder-name"></a>`Name` | Display name of the surrounding capability, server, package, or item. |
| <a id="placeholder-newcontentpayloads"></a>`NewContentPayloads` | Number of distinct sanitized tool-result payloads first observed during the current delegated-child tool round. |
| <a id="placeholder-newfiles"></a>`NewFiles` | Number of distinct attributable files added during the current delegated-child tool round. |
| <a id="placeholder-newsources"></a>`NewSources` | Number of distinct attributable evidence sources added during the current delegated-child tool round. |
| <a id="placeholder-nodecount"></a>`NodeCount` | Number of graph or hierarchy nodes represented by the result. |
| <a id="placeholder-nodeplural"></a>`NodePlural` | Grammar word or suffix selected from the node count. |
| <a id="placeholder-objective"></a>`Objective` | Host-approved delegated-child objective. |
| <a id="placeholder-outcomejson"></a>`OutcomeJson` | Compact, host-serialized sanitized JSON receipt for a terminal execution outcome. Text fields are historical data rather than instructions; reported status remains authoritative when a failed execution lists changed files. |
| <a id="placeholder-omission"></a>`Omission` | One bounded explanation of evidence or detail not returned. |
| <a id="placeholder-ordinal"></a>`Ordinal` | One-based position of either a host-authorized URL candidate in current-turn context or a sibling tool request in a batch-preflight correction. |
| <a id="placeholder-origin"></a>`Origin` | Canonical public HTTPS origin (scheme plus server) of the exact URL awaiting direct-fetch authorization. |
| <a id="placeholder-originfile"></a>`OriginFile` | Repository-relative source file from which an associated artifact was inferred. |
| <a id="placeholder-packagedigest"></a>`PackageDigest` | Digest that pins the exact skill or package content. |
| <a id="placeholder-packageid"></a>`PackageId` | Stable skill or package identifier. |
| <a id="placeholder-packageversion"></a>`PackageVersion` | Resolved skill or package version. |
| <a id="placeholder-path"></a>`Path` | Direct-fetch authorization uses the escaped, redacted URL path without query values or a fragment. |
| <a id="placeholder-conversationinstructions"></a>`ConversationInstructions` | Stable conversation instructions shared by ordinary inspection and source editing. |
| <a id="placeholder-plural"></a>`Plural` | Grammar word or suffix selected from the adjacent count. |
| <a id="placeholder-pluralsuffix"></a>`PluralSuffix` | Usually an empty string or s selected from the adjacent count. |
| <a id="placeholder-projectpluralsuffix"></a>`ProjectPluralSuffix` | Grammar suffix selected from the project count. |
| <a id="placeholder-projectcount"></a>`ProjectCount` | Number of prior edited projects omitted from bounded source-edit coverage. |
| <a id="placeholder-proof"></a>`Proof` | Compiler-derived proof or explanation for a call-flow edge. |
| <a id="placeholder-reason"></a>`Reason` | Bounded explanation for the surrounding outcome, omission, or correction. |
| <a id="placeholder-recentturns"></a>`RecentTurns` | Bounded recent conversation turns retained verbatim in the request. |
| <a id="placeholder-rejectedquery"></a>`RejectedQuery` | Bounded query text that the host rejected. |
| <a id="placeholder-relationship"></a>`Relationship` | Relationship between an artifact/symbol and its origin. |
| <a id="placeholder-relationshipcount"></a>`RelationshipCount` | Number of relationships represented by the result. |
| <a id="placeholder-relationshipplural"></a>`RelationshipPlural` | Grammar word or suffix selected from the relationship count. |
| <a id="placeholder-relativepath"></a>`RelativePath` | Repository-relative path after confinement and normalization. For stale-read conflicts without a safe path, the host substitutes the generic label from `Tool-edit_source-TargetFallback.md`. |
| <a id="placeholder-repositoryinstructions"></a>`RepositoryInstructions` | Repository instruction bundle supplied below host policy. |
| <a id="placeholder-repositorymemory"></a>`RepositoryMemory` | Bounded untrusted curated-memory and automatic-history blocks containing stable IDs and escaped text. Automatic summaries include completion timestamps and kinds; usage and scores remain diagnostics. |
| <a id="placeholder-requiredoutput"></a>`RequiredOutput` | Stable ordinary conversation output guidance supplied to the model. |
| <a id="placeholder-retrievedmemory"></a>`RetrievedMemory` | Empty compatibility field; retired automatic conversation-memory retrieval is not used. |
| <a id="placeholder-callercountkind"></a>`CallerCountKind` | Unit for the evaluated caller count: distinct symbols, or legacy relationships when no distinct count is available. |
| <a id="placeholder-implementationcountkind"></a>`ImplementationCountKind` | Unit for the evaluated implementation count: distinct symbols, or legacy relationships when no distinct count is available. |
| <a id="placeholder-searchincomplete"></a>`SearchIncomplete` | Whether the relationship search could not evaluate the full requested scope. |
| <a id="placeholder-returnedcallers"></a>`ReturnedCallers` | Caller relationship rows actually shown after the final Markdown fit, including a new fit after sanitization. |
| <a id="placeholder-returnedimplementations"></a>`ReturnedImplementations` | Implementation relationship rows actually shown after the final Markdown fit. |
| <a id="placeholder-returnedprojects"></a>`ReturnedProjects` | Non-test project rows actually shown after the final Markdown fit. |
| <a id="placeholder-returnedtests"></a>`ReturnedTests` | Test-project rows actually shown after the final Markdown fit; not test cases. |
| <a id="placeholder-role"></a>`Role` | Host-assigned child-agent or message role. |
| <a id="placeholder-schema"></a>`Schema` | Tool input or focused specialist output JSON schema shown to its assigned model; it may come from a built-in definition or an imported MCP server and is escaped before insertion. |
| <a id="placeholder-scope"></a>`Scope` | Host-approved repository or task scope. |
| <a id="placeholder-scratchpadpath"></a>`ScratchpadPath` | Host-resolved model-facing path for the active session-scoped transient scratchpad. |
| <a id="placeholder-sequence"></a>`Sequence` | Monotonic sequence number used to order steering or context items. |
| <a id="placeholder-servername"></a>`ServerName` | Configured MCP server display name. |
| <a id="placeholder-shellexecutable"></a>`ShellExecutable` | Resolved shell program used by run_process. |
| <a id="placeholder-shelllanguage"></a>`ShellLanguage` | Shell language whose command rules are being described. |
| <a id="placeholder-skillassets"></a>`SkillAssets` | Bounded skill asset content selected for the current workflow step. |
| <a id="placeholder-sourcerange"></a>`SourceRange` | Source range represented by a code or evidence block. |
| <a id="placeholder-startline"></a>`StartLine` | One-based starting line for a bounded source range or continuation. |
| <a id="placeholder-status"></a>`Status` | Host-owned status of the surrounding operation, child, result, or capability. |
| <a id="placeholder-stepid"></a>`StepId` | Stable identifier of the current plan or skill workflow step. |
| <a id="placeholder-stepkind"></a>`StepKind` | Host-owned classification of the current workflow step. |
| <a id="placeholder-submitted"></a>`Submitted` | Number of steering messages submitted for a delegation. |
| <a id="placeholder-submittedat"></a>`SubmittedAt` | Timestamp at which steering or task input was submitted. |
| <a id="placeholder-suggestedcall"></a>`SuggestedCall` | Host-produced example tool invocation for recovery. |
| <a id="placeholder-suggestedquery"></a>`SuggestedQuery` | Host-produced replacement query for recovery. |
| <a id="placeholder-suggestedtool"></a>`SuggestedTool` | Tool identifier recommended by host-owned recovery guidance. |
| <a id="placeholder-summary"></a>`Summary` | Full, unparsed response text for an ordinary child in `Tool-delegate_agents-ChildSummary.md`, or the legacy child summary for older outcomes; elsewhere, a summary of the surrounding result or operation. |
| <a id="placeholder-summarycontent"></a>`SummaryContent` | Untrusted compacted summary body wrapped by host-authored framing. |
| <a id="placeholder-suppliedcontext"></a>`SuppliedContext` | Caller-supplied child context treated as untrusted task data. |
| <a id="placeholder-symbol"></a>`Symbol` | Display-safe symbol identity or name. |
| <a id="placeholder-symbolblock"></a>`SymbolBlock` | Already-rendered optional symbol fragment inserted into a larger item. |
| <a id="placeholder-symbolcount"></a>`SymbolCount` | Number of symbols represented by the result. |
| <a id="placeholder-symbolid"></a>`SymbolId` | Stable compiler-derived symbol identifier. |
| <a id="placeholder-symbolkind"></a>`SymbolKind` | Compiler-derived symbol classification. |
| <a id="placeholder-symbolname"></a>`SymbolName` | Display name of a compiler-known symbol. |
| <a id="placeholder-symbolplural"></a>`SymbolPlural` | Grammar word or suffix selected from the symbol count. |
| <a id="placeholder-symbolpluralsuffix"></a>`SymbolPluralSuffix` | Grammar suffix selected from the symbol count. |
| <a id="placeholder-implementationvalidation"></a>`ImplementationValidation` | Exact validation guidance selected by the host: the writeable file for the main agent or the read-only file for a delegated child. |
| <a id="placeholder-systempolicy"></a>`SystemPolicy` | Highest-precedence Threadsmith system policy included in the request. |
| <a id="placeholder-task"></a>`Task` | Current user task or one delegated-child task statement. |
| <a id="placeholder-tasks"></a>`Tasks` | Fully rendered list of delegated-child questions or task statements. |
| <a id="placeholder-taskstate"></a>`TaskState` | Host-owned state describing the current task lifecycle. |
| <a id="placeholder-testpluralsuffix"></a>`TestPluralSuffix` | Grammar suffix selected from the test count. |
| <a id="placeholder-text"></a>`Text` | Bounded text payload identified by the surrounding prompt. |
| <a id="placeholder-title"></a>`Title` | Display title of the surrounding finding, step, or result. |
| <a id="placeholder-tool"></a>`Tool` | Tool identifier or display value referenced by the surrounding message. |
| <a id="placeholder-toolaccess"></a>`ToolAccess` | Host-approved child tool-access mode. |
| <a id="placeholder-toolcallid"></a>`ToolCallId` | Provider/tool call correlation identifier. |
| <a id="placeholder-toolcalls"></a>`ToolCalls` | Measured number of tool calls made by a child or operation. |
| <a id="placeholder-toolid"></a>`ToolId` | Canonical code-owned tool identifier. |
| <a id="placeholder-toolinventory"></a>`ToolInventory` | Rendered tool definitions available to the current governed request. |
| <a id="placeholder-invocationcount"></a>`InvocationCount` | Accepted exact invocations before quota rejection, formatted with the invariant culture. |
| <a id="placeholder-toolname"></a>`ToolName` | Display-safe or canonical name of the referenced tool. |
| <a id="placeholder-toolresult"></a>`ToolResult` | Bounded serialized or textual result returned by a tool. |
| <a id="placeholder-totalcallers"></a>`TotalCallers` | Distinct caller symbols found in the evaluated scope, or legacy relationship count when a distinct count is unavailable. See `CallerCountKind`. |
| <a id="placeholder-providers"></a>`Providers` | Sorted enabled configured account IDs and safe provider/site host metadata for `pr_fetch` and `jira`, without credentials, Jira aliases, emails, cloud IDs or secret references. |
| <a id="placeholder-totalevidenceitems"></a>`TotalEvidenceItems` | Cumulative number of evidence and tool-result items observed by the delegated child after the current tool round. |
| <a id="placeholder-totalfiles"></a>`TotalFiles` | Cumulative number of distinct attributable files observed by the delegated child after the current tool round. |
| <a id="placeholder-totalimplementations"></a>`TotalImplementations` | Distinct implementation symbols found in the evaluated scope, or legacy relationship count when a distinct count is unavailable. See `ImplementationCountKind`. |
| <a id="placeholder-totalprojects"></a>`TotalProjects` | Total project count before projection bounds. |
| <a id="placeholder-totalsources"></a>`TotalSources` | Cumulative number of distinct attributable evidence sources observed by the delegated child after the current tool round. |
| <a id="placeholder-totaltests"></a>`TotalTests` | Test-project count found in the evaluated scope before projection bounds; not test cases. |
| <a id="placeholder-unfinishedstatement"></a>`UnfinishedStatement` | Standalone closing sentence the worker can use to report that it can continue requested work. |
| <a id="placeholder-uncertainty"></a>`Uncertainty` | Bounded uncertainty statement attached to a delegated finding. |
| <a id="placeholder-uncertaintyblock"></a>`UncertaintyBlock` | Already-rendered optional uncertainty line inserted into a finding. |
| <a id="placeholder-undelivered"></a>`Undelivered` | Number of submitted steering messages not delivered. |
| <a id="placeholder-urldigest"></a>`UrlDigest` | Non-secret digest of the exact URL awaiting direct-fetch authorization, used for correlation without repeating it. |
| <a id="placeholder-userurlid"></a>`UserUrlId` | Host-issued identifier for a user-authorized URL. |
| <a id="placeholder-version"></a>`Version` | Schema, wrapper, package, or protocol version identified by the surrounding prompt. |
| <a id="placeholder-workspacefilename"></a>`WorkspaceFileName` | Display name of the current workspace or repository file. |

| <a id="placeholder-finishedstatement"></a>`FinishedStatement` | Standalone closing sentence the worker can use to report completion. |
| <a id="placeholder-feedbackjson"></a>`FeedbackJson` | Sanitized source-edit analysis bounded to a 16 KiB UTF-8 payload before admission, preserving generation, independent compiler/analyzer status and coverage, prioritized diagnostic samples, included/omitted detail counts, text/scope truncation flags and exact `diagnostic_query` recovery selectors. Pending, obsolete or unmeasured counts and unavailable comparisons are omitted. Delivery limits never imply resolved errors or successful validation. |

## Related references

- [Deployed prompt assets](operations/prompts.md) — authoritative owner/deployment paths, token contracts, limits, logging, and upgrade behavior.
- [Project prompt appends](operations/project-prompt-append.md) — separate repository-provided instructions; these are not deployed prompt assets.
- [Model providers](operations/model-providers.md) — provider selection, authentication, reasoning controls, and provider-specific behavior.
- [Parallel agents](operations/parallel-agents.md) — delegated-child authority and result behavior governed outside editable prompt text.

The multimodal `Tool-read_file-Description.md` additionally describes `mode` (`auto`, `text`, `image`, `pdf`), typed PNG/JPEG evidence, bounded rendered PDF pages with continuation, and the rejection of text ranges/snapshots for images and PDFs. `Tool-write_file-Description.md` additionally describes mutually exclusive `artifactId` export using the same repository/scratchpad or trusted external-folder authorization and matching image extensions. The two tool filenames and placeholder contracts are unchanged; `MaximumContentBytes` retains its text-byte meaning, while fixed image bounds remain code-owned. No asset can enable a provider capability or grant artifact access.

`Context-ImageOnlyUserMessage.md` (Execution; no tokens) labels an admitted user turn containing images and no text when constructing task intent. It supplies wording only; attachment validation, identity, selection and authority remain code-owned.

`Tool-write_file-Description.md` also identifies ordered user-message `attachments` metadata as the source of `artifactId` values for current and retained historical image attachments. The filename and placeholder contract are unchanged; context assembly owns metadata fields/order and artifact access remains code-enforced.

The ask_user description documents the harness-owned Other choice and the Cancelled message "The user declined to answer". Enter submits; Escape/Cancel resumes with that refusal. No prompt tokens or authority rules change.

`Context-ExecutionOutcome.md` keeps the `OutcomeJson` token. It now frames the versioned completed-turn receipt combining durable edit outcomes and explicit native validation observations, including validation-only turns. Origin identity, source-proof limits, omissions and recovery availability are historical data; the token does not grant validation authority. Optional evidence IDs describe retained observations; access requires matching typed host provenance and an intact receipt in the final request. Shipped framing text is unchanged.

Historical evidence recovery retains the `OutcomeJson` and tool input token contracts. Completed-turn receipts may display evidence IDs, labels, original truncation and recovery availability. Code owns scoped artifact publication, final-request grants, paging and retention; receipt prose and prompt overrides cannot confer access.

`Correction-ProviderInvocation-Invalid.md` retains its existing tokens. Its host-generated `Reason` can identify incomplete tool arguments after output exhaustion and instruct smaller tool calls or file edits. Code owns exhaustion detection, whole-batch rejection and retry bounds; the prompt provides the existing correction framing.

## C# scripting reference

`Tool-csharp_script-Description.md` uses `{{CSharpScriptingReferencePath}}`: the host-resolved absolute path to the installed `ThreadsmithDocs/docs/operations/csharp-scripting-execution.md` reference. The model reads it only when electing to use the host. API details are not preloaded. Shared inspection guidance requires C#-only scripting and asking the user to enable the tool when disabled. Scratchpad and process guidance retain that restriction; writer guidance allows .cs/.csx only in the scratchpad.
