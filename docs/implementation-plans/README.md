# Threadsmith.NET — Implementation Planning

This package contains durable planning context, active and historical implementation documents, milestone capability contracts, acceptance specifications, and maintained manual procedures.

Read [planning governance](planning-governance.md) before changing this package. Current milestone lifecycle status lives only in [the milestone index](milestones.md).

## Working with an implementation document

- [Release run-history readers before yielding](maintenance-run-history-readers.md)
- [Compaction sanitization recovery](maintenance-compaction-sanitization.md)
- [Assigned models and child compaction](maintenance-assigned-model-compaction.md)

- [Subagent inspection access](maintenance-subagent-inspection-access.md)
- [Ask-user clarification](maintenance-ask-user.md)
- [Bordered fenced content and clipboard copy](maintenance-fenced-code-copy.md)

1. Read `planning-governance.md`, `00-shared-context.md`, and the applicable DOX chain.
2. Read the active implementation document's status, delivery track, prerequisites, architectural context, tasks, tests, and acceptance criteria.
3. Read the cited ADRs, guardrails, capability contracts, acceptance scenarios, and implemented contracts.
4. Satisfy explicit prerequisites before implementation; unrelated work may proceed when its own prerequisites are satisfied.
5. Update acceptance scenarios only when observable behavior or durable acceptance invariants change.
6. Update the manual test plan only when an executable user/operator verification procedure changes.
7. Update user, operator, architecture, or DOX documents only when their durable owned contracts change.
8. Record work-item completion in the active implementation document. Do not reopen completed milestone details or synchronize completion prose across the package.

## Authority and navigation

| File | Purpose |
|---|---|
| `planning-governance.md` | Authority map, lifecycle, completed-contract freeze, maintenance track, and minimal-update rules. |
| `00-shared-context.md` | Durable architecture, implementation boundaries, and implementation-document template. |
| `milestones.md` | Sole current milestone lifecycle-status index. |
| `milestones/milestone-*.md` | Durable milestone capability contracts. Completed contracts are frozen. |
| `milestones/maintenance-track.md` | Standing behavior-preserving remediation contract. |
| `milestones/dependency-dag.md` | Milestone-level legal sequencing and parallelization only. |
| `acceptance-scenarios.md` | Product-level behavioral acceptance specifications. |
| `manual-test-plan.md` | Executable manual regression procedures. |
| `plan-46-parity-fixture-spec.md` | Normative compatibility fixture specification. |
| `m4-review-remediation.md` | Historical review-remediation record. |

## Implementation-document index

This table is navigation only. Each active document owns its status, delivery track, and prerequisites.

| # | File | Capability |
|---|---|---|
| Maintenance | [C# script source view](csharp-script-source-view-implementation-plan.md) | Bounded live source preview and exact-copy detail modal |
| Maintenance | [C# script file input](csharp-script-file-input-implementation-plan.md) | Inline or repository-contained file source through shared script execution |
| Maintenance | [Shell variable and environment syntax](maintenance-shell-variables.md) | Variable setup and expansion through shared command admission |
| Maintenance | [Scratchpad file listing](maintenance-scratchpad-listing.md) | Explicit bounded scratchpad inventory through the existing file tool |
| 121 | [Guided command policy authoring](plan-121-command-policy-authoring.md) | Sequential modal for shell policy JSON generation and review |
| M36 | [Tool statistics](Threadsmith-tool-statistics-implementation-plan.md) | Persistent repository tool counts, durations and shared reset controls |
| Maintenance | [maintenance-early-startup-modal.md](maintenance-early-startup-modal.md) | Early startup modal with timed operation states and bounded progress display |
| Maintenance | [maintenance-strict-semantic-memory-recall.md](maintenance-strict-semantic-memory-recall.md) | Mandatory semantic admission for automatic ordinary and intelligence recall |
| 1 | `plan-01-repository-bootstrap.md` | Repository bootstrap and architecture enforcement |
| 2 | `plan-02-core-commands-events-projections.md` | Core commands, events, projections, and cancellation |
| 3 | `plan-03-tui-application-shell.md` | Conversation-first inline terminal |
| 4 | `plan-04-deterministic-fake-model.md` | Deterministic fake model and scripted session |
| 5 | `plan-05-repository-solution-lifecycle.md` | Repository and solution lifecycle |
| 6 | `plan-06-roslyn-msbuild-semantic-discovery.md` | Roslyn/MSBuild semantic discovery |
| 7 | `plan-07-model-provider-abstraction.md` | Model provider abstraction and OpenAI-compatible adapter |
| 8 | `plan-08-tool-contracts-registry-readonly-tools.md` | Tool contracts, registry, policy, and read-only tools |
| 9 | `plan-09-context-governor-structured-planning.md` | Context governor and structured planning |
| 10 | `plan-10-transactional-workspace-text-mutations.md` | Transactional workspace and text mutations |
| 11 | `plan-11-roslyn-semantic-mutation-operations.md` | Roslyn semantic mutation operations |
| 12 | `plan-12-build-diagnostics-baseline-classification.md` | Build, diagnostics, and baseline classification |
| 13 | `plan-13-test-discovery-selection-execution.md` | Test discovery, selection, and execution |
| 14 | `plan-14-extension-abstractions-package.md` | Extension abstractions package |
| 15 | `plan-15-extension-discovery-collectible-load-context.md` | Extension discovery and collectible load context |
| 16 | `plan-16-extension-capability-registry-leases.md` | Extension capability registry and leases |
| 17 | `plan-17-extension-unload-verification-hot-replacement.md` | Extension unload verification and hot replacement |
| 18 | `plan-18-persistence-completion-session-restoration.md` | Persistence completion and session restoration |
| 19 | `plan-19-mcp-adapter.md` | MCP adapter |
| 20 | `plan-20-operational-hardening.md` | Operational hardening |
| 21 | `plan-21-sdk-stdio-mcp-transport.md` | SDK-backed stdio MCP transport |
| 22 | `plan-22-sdk-http-sse-mcp-transport.md` | SDK-backed HTTP/SSE MCP transport and operations doc |
| 23 | `plan-23-interactive-oauth-sso.md` | Interactive OAuth 2.0 SSO for MCP HTTP transports |
| 24 | `plan-24-tui-semantic-styles-theme-contracts.md` | Terminal-native defaults, semantic text roles, and theme contracts |
| 25 | `plan-25-configured-themes-theme-command.md` | Configured theme arrays, built-in themes, and `/theme` selection |
| 26 | `plan-26-tui-session-footer.md` | Footer feasibility gate, status layout, context usage, and session tokens |
| 27 | `plan-27-tool-enable-disable-tools-command.md` | Repository tool availability and `/tools` |
| 28 | `plan-28-new-tools-tool-level-config.md` | Date/time, isolated C# scripting, and tool configuration |
| 29 | `plan-29-solution-memory-repo-initialization.md` | Solution memory and repository initialization |
| 30 | `plan-30-mutation-approval-policy.md` | Mutation approval policy and `/policy` |
| 31 | `plan-31-polymorphic-model-provider-configuration.md` | Polymorphic provider/model configuration, registry, and ID-based layering |
| 32 | `plan-32-openai-compatible-provider-project.md` | Separate OpenAI-compatible provider project and legacy migration |
| 33 | `plan-33-conversation-archive-memory-contracts.md` | Durable conversation archive, modes, structured memory, provenance, and restoration |
| 34 | `plan-34-governed-conversation-compaction-retrieval.md` | Governed promotion, compaction, retrieval, supersession, and invalidation |
| 35 | `plan-35-conversation-context-assembly-inspection.md` | Conversation-aware assembly, mode controls, pressure reduction, and inspection |
| 36 | `plan-36-web-search-tool.md` | User-consented governed web search tool and provider adapter |
| 37 | `plan-37-approved-plan-execution-orchestration.md` | Approved-plan implementation, transactional mutation, validation, correction, and durable resume |
| 38 | `plan-38-in-process-parallel-agents-isolated-workers.md` | In-process parallel research, isolated non-overlapping workers, structured review, and parent integration |
| 39 | `plan-39-governed-skills-reusable-workflows.md` | Scoped, verified declarative skills and host-owned reusable workflows |
| 40 | `plan-40-lifecycle-hooks-policy-automation.md` | Typed advisory lifecycle hooks and managed blocking policy automation |
| 41 | `plan-41-git-repository-package-inventory-tools.md` | Typed Git history/comparison and .NET repository/package inventory |
| 42 | `plan-42-dotnet-health-validation-diagnostic-test-tools.md` | NuGet health and structured validation, diagnostic, and test tools |
| 43 | `plan-43-advanced-csharp-semantic-inspection-tools.md` | Call hierarchy, symbol impact, C# pattern search, and generated-code inspection |
| 44 | `plan-44-structured-file-lifecycle-mutations.md` | Governed create/delete/move mutation primitives |
| 45 | `plan-45-cross-platform-release-installers.md` | Self-contained cross-platform release bundles and repository-hosted installers |
| 46 | `plan-46-openai-compatible-reasoning-compatibility.md` | Typed OpenAI-compatible reasoning controls, mappings, request additions, and response normalization |
| 47 | `plan-47-claude-skill-compatibility.md` | Standard Claude-style `SKILL.md` discovery, adaptation, exact enablement, and governed invocation |
| 48 | `plan-48-repository-model-selection.md` | `/models`, repository provider/model/reasoning memory, runtime switching, and context-capacity refresh |
| 49 | `plan-49-operation-duration-activity-lifecycle.md` | Default-on request/tool/MCP duration display and transient activity lifecycle |
| 50 | `plan-50-openai-codex-responses-oauth-provider.md` | Native OpenAI Codex Responses/OAuth provider and authenticated model discovery |
| 51 | `plan-51-wire-cache-telemetry-canonical-tools.md` | Exact wire/cache telemetry, canonical native tools, and duplicate-schema removal |
| 52 | `plan-52-structured-chronological-model-requests.md` | Structured chronological messages and append-only tool continuations |
| 53 | `plan-53-hierarchical-repository-instruction-bundles.md` | Hierarchical AGENTS.md and prompt-append instruction bundles |
| 54 | `plan-54-cache-aware-context-evidence-compaction.md` | Volatility-aware layout, deterministic evidence, and cache-aware compaction |
| 55 | `plan-55-provider-cache-acceleration-stateful-continuation.md` | Explicit provider caching and recoverable stateful continuation |
| 56 | `plan-56-session-lifecycle-resume-clone.md` | Atomic `/new`, `/resume`, and `/clone` persisted-session lifecycle |
| 57 | `plan-57-parallelized-tool-support.md` | Host-proven effect conflicts and actual bounded parallel sibling-tool execution |
| 58 | `plan-58-governed-web-fetch.md` | Progressively disclosed, consented, SSRF-safe retrieval of bounded readable HTTPS content |
| 59 | `plan-59-interactive-mcp-lifecycle-management.md` | Interactive/headless MCP profile, capability, authentication, diagnostic, and lifecycle management |
| 60 | `plan-60-first-class-code-review-ci-agent.md` | Deterministic introduced-change review, finding lifecycle, CI/SARIF gating, and provider publication boundaries |
| 61 | `plan-61-low-friction-web-fetch-authorization.md` | Current-user URL references, inline exact direct-fetch approval, and headless authorization parity |
| 62 | `plan-62-extensible-secret-discovery.md` | Provider-neutral secret resolution, typed secret-aware configuration, and user/repository/environment providers |
| 63 | `plan-63-markdown-console-rendering.md` | Safe ordered semantic answer documents with existing TUI compatibility gates |
| 64 | `plan-64-architectural-review-issues-to-address.md` | Evidence-backed architectural review remediation, beginning with safe command telemetry middleware activation |
| 65 | `plan-65-application-composition-boundaries.md` | Cohesive non-owning application composition inputs with preserved manual async lifecycle ownership |
| 66 | `plan-66-extension-generation-readonly-capabilities.md` | Cached live read-only extension capability views preserving host registration and unload clearing |
| 67 | `plan-67-secondary-http-connection-lifetimes.md` | Bounded pooled connection lifetimes for host-owned long-lived secondary HTTP clients |
| 68 | `plan-68-profile-guided-text-allocation-reduction.md` | Evidence-gated allocation reduction in SSE, sanitizer, and TUI text paths |
| 69 | `plan-69-release-license-policy-and-evidence.md` | Reviewed release-license policy, closure evidence, and Windows runtime decision |
| 70 | `plan-70-deterministic-attribution-and-sbom-generation.md` | Deterministic third-party attribution and SBOM generation |
| 71 | `plan-71-rid-runtime-legal-staging.md` | RID-specific self-contained runtime legal staging and provenance |
| 72 | `plan-72-public-release-license-gates.md` | Artifact-first six-RID public release licensing gates |
| 73 | `plan-73-codex-style-tui-tool-and-diff-presentation.md` | Codex-style completed-tool blocks and mutation-diff presentation refinements |
| 74 | `plan-74-roslyn-based-pre-mutation-analysis.md` | In-memory Roslyn pre-mutation diagnostics and proposal-phase repair |
| 75 | `plan-75-plan-approval-policy-and-sanity-checks.md` | Plan approval policy, repository sanity checks, and plan-revision repair |
| 76 | `plan-76-plan-approval-policy-storage-boundaries.md` | Plan-policy repository persistence and user trust-grant storage boundaries |
| 77 | `plan-77-shared-codex-style-tui-lifecycle-blocks.md` | Shared Codex-style TUI lifecycle blocks for tools, plans, and semantic checks |
| 78 | `plan-78-repository-scoped-cross-session-memory.md` | Repository-scoped cross-session memory in the existing ignored repo SQLite store |
| 79 | `plan-79-packaged-local-documentation-help-skill.md` | Packaged local documentation bundle and maintained natural Q&A skill |
| 80 | `plan-80-active-turn-tool-continuation-compaction.md` | Token-aware active-turn tool continuation compaction |
| 81 | `plan-81-roslyn-code-explore-exact-anchors-and-source.md` | Exact symbol/path exploration with source-bearing Roslyn results |
| 82 | `plan-82-roslyn-code-explore-multi-anchor-flow.md` | Multi-anchor semantic flow, dispatch branches, and blast radius |
| 83 | `plan-83-roslyn-code-explore-natural-language-ranking.md` | Natural-language anchor discovery and structural source allocation |
| 84 | `plan-84-context-aware-code-explore-source-deduplication.md` | Context-proven cross-call source-range deduplication |
| 85 | `plan-85-code-explore-associated-non-csharp-artifacts.md` | Bounded associated prompt, configuration, and project artifacts |
| 86 | `plan-86-pi-style-active-turn-summary.md` | Pi-style active-turn summary compaction |
| 88 | `plan-88-unified-model-correction-loop-substrate.md` | Conversation-native corrective messages |
| 88.1 | `plan-88.1-complete-conversation-native-correction-migration.md` | Conversation-native correction migration follow-up |
| 89 | `plan-89-code-explore-agent-sufficiency-ranking-adaptive-output.md` | Code explore configuration and source allocation |
| 90 | `plan-90-deployable-prompt-assets.md` | Deployable Markdown prompt assets and cached injectable prompt loading |
| 91 | `plan-91-create-sub-agent-delegation-tool.md` | Model-callable sub-agent delegation tool, steering, and double-Esc cancellation |
| 92 | `plan-92-advanced-semantic-tool-schema-maintenance.md` | Advanced semantic model-facing schema simplification and projection hardening |
| 93 | `plan-93-codex-headless-auth-json-numeric-compatibility.md` | Codex headless OAuth JSON numeric compatibility |
| 94 | `plan-94-code-explore-agent-execution-quality.md` | Code explore agent-execution ranking and presentation quality |
| 95 | `plan-95-subagent-efficiency-code-explore-role-model-routing.md` | Subagent efficiency and residual code explore precision |
| 95.1 | `plan-95.1-subagent-role-runners-and-role-model-assignment.md` | Runnable subagent roles and role-based model assignment |
| 96 | `plan-96-active-run-steering-and-double-escape.md` | Serialized active-run steering and double-Escape cancellation |
| 97 | `plan-97-external-semantic-refresh.md` | Background external-change semantic refresh, stale-request admission, and manual recovery |
| 98 | `plan-98-frontend-neutral-interaction-coordination.md` | Frontend-neutral interaction coordination and Markdown presentation extraction |
| 99 | `plan-99-test-fixture-scope-determinism-cleanup.md` | Proportionate deterministic test fixtures and resource hygiene |
| 100 | `plan-100-tuikit-alternate-interactive-frontend.md` | Selectable TUIKit full-screen frontend with fixed session status |
| 101 | `plan-101-tuikit-command-palette-autocomplete.md` | TUIKit fuzzy command palette and inline slash-command completion |
| 102 | `plan-102-code-explore-schema-help-and-tool-selection.md` | Code explore argument help and task-appropriate tool selection |
| 103 | `plan-103-model-managed-repository-memories.md` | Model-managed repository memories with injectable local embeddings and hybrid retrieval |
| 104 | `plan-104-anthropic-sdk-provider.md` | Native Anthropic SDK provider, API-key model discovery, thinking continuity and prompt caching |
| 106 | [plan-106-shell-command-policy.md](plan-106-shell-command-policy.md) | Shared action policies, composable matchers, scoped approvals, and default-deny shell control |
| 107 | `plan-107-tui-mermaid-text-rendering.md` | Configurable Mermaid text diagrams in streaming TUIKit output |
| 108 | `plan-108-focused-review-skills.md` | Public review workflow with private skill-bound specialist reviewers |
| 109 | `plan-109-context-usage-inspector.md` | Ordered context usage inspection with native TUIKit charts and per-source accounting |
| 110 | `plan-110-provider-backed-pr-fetch.md` | Provider-backed PR retrieval, shared run caching, and common duplicate-invocation policy |
| 111 | `plan-111-jira-ticket-tool.md` | Jira ticket body retrieval with trusted account profiles and operation-kind extensibility |
| 112 | `plan-112-incremental-approved-plan-execution.md` | Incremental approved-plan execution with small mutation batches and shared correction/presentation |
| 113 | `plan-113-supersession-aware-active-context-management.md` | Active context management plan index |
| 113.1 | `plan-113.1-active-context-budget-protection-and-measurement.md` | Active context budget protection and measurement |
| 113.2 | `plan-113.2-deterministic-active-context-deduplication.md` | Deterministic active context deduplication and recovery |
| 113.3 | `plan-113.3-measured-active-context-expansion.md` | Measured active context expansion |
| 115 | [plan-115-tuikit-stable-release-upgrade.md](plan-115-tuikit-stable-release-upgrade.md) | TUIKit stable release upgrade, frontend compatibility, and release evidence |
| 116 | [plan-116-session-scratchpad.md](plan-116-session-scratchpad.md) | Configurable session-scoped scratchpad with bounded tool authority and lifecycle cleanup |
| 117 | [plan-117-roslyn-dotnet-semantic-toolchain-upgrade.md](plan-117-roslyn-dotnet-semantic-toolchain-upgrade.md) | Roslyn 5.9 and .NET 10 semantic toolchain upgrade with compatibility, load measurement, and release gates |
| 118 | [plan-118-staged-semantic-readiness-and-compilation-warming.md](plan-118-staged-semantic-readiness-and-compilation-warming.md) | Staged semantic readiness with demand-driven project preparation and bounded background warming |
| 119 | [plan-119-in-process-tui-automation-api.md](plan-119-in-process-tui-automation-api.md) | In-process public API for read-only-composer TUI automation and final-answer streaming |
| 120 | [plan-120-multimodal-input-and-file-output.md](plan-120-multimodal-input-and-file-output.md) | Multimodal model capabilities, image input and generated file export |
| Maintenance | [maintenance-extension-secrets-and-configuration.md](maintenance-extension-secrets-and-configuration.md) | Extension settings snapshots and admitted secret access |
| Maintenance | [maintenance-pdf-reading-and-binary-read-details.md](maintenance-pdf-reading-and-binary-read-details.md) | Bounded PDF page reading and binary byte-count presentation |
| Maintenance | [maintenance-image-storage-and-pdf-resolution.md](maintenance-image-storage-and-pdf-resolution.md) | Image storage capacity and PDF render configuration |
| Maintenance | [maintenance-image-pipeline-performance.md](maintenance-image-pipeline-performance.md) | Bounded image cleanup and UTF-8 request serialization |
| Maintenance | [maintenance-attachment-progress.md](maintenance-attachment-progress.md) | Clipboard attachment progress and repeat-paste recovery |
| Maintenance | [maintenance-quit-with-attachments.md](maintenance-quit-with-attachments.md) | Quit with pending image attachments |
| Maintenance | [maintenance-multimodal-fixture-paths.md](maintenance-multimodal-fixture-paths.md) | Physical temporary paths for multimodal export tests |
| Maintenance | [maintenance-release-prompt-owner.md](maintenance-release-prompt-owner.md) | Release validation of repository intelligence prompt assets |
| Maintenance | [maintenance-tool-image-admission.md](maintenance-tool-image-admission.md) | Aggregate tool-image admission and recoverable omission receipts |
| Maintenance | [maintenance-historical-image-admission.md](maintenance-historical-image-admission.md) | Historical image capacity and explicit omission receipts |
| — | [threadsmith-memory-reconciliation-concept-recall-implementation-plan.md](threadsmith-memory-reconciliation-concept-recall-implementation-plan.md) | Repository memory reconciliation and concept-aware recall |
| — | [threadsmith-repository-intelligence-and-archeology-implementation-plan.md](threadsmith-repository-intelligence-and-archeology-implementation-plan.md) | Repository Intelligence and Archeology incremental implementation tasks |
| T01 | [t01-dormant-assembly-boundary.md](repository-intelligence-and-archeology/t01-dormant-assembly-boundary.md) | Establish the dormant assembly boundary |
| T02 | [t02-activation-and-cancellation.md](repository-intelligence-and-archeology/t02-activation-and-cancellation.md) | Add trusted activation and cancellation controls |
| T03 | [t03-governed-operation-routing.md](repository-intelligence-and-archeology/t03-governed-operation-routing.md) | Route feature operations through host governance |
| T04 | [t04-pinned-identity-and-structural-facts.md](repository-intelligence-and-archeology/t04-pinned-identity-and-structural-facts.md) | Capture pinned identity and bounded structural facts |
| T05 | [t05-evidence-and-episode-candidates.md](repository-intelligence-and-archeology/t05-evidence-and-episode-candidates.md) | Build normalized evidence and bounded episode candidates |
| T06 | [t06-bounded-model-interpretation.md](repository-intelligence-and-archeology/t06-bounded-model-interpretation.md) | Add bounded interpretation using shared model execution |
| T07 | [t07-invocation-only-archeology.md](repository-intelligence-and-archeology/t07-invocation-only-archeology.md) | Deliver invocation-only Archeology |
| T08 | [t08-canonical-records-and-storage.md](repository-intelligence-and-archeology/t08-canonical-records-and-storage.md) | Add local canonical records and atomic storage |
| T09 | [t09-validation-and-reconciliation.md](repository-intelligence-and-archeology/t09-validation-and-reconciliation.md) | Implement validation and reconciliation |
| T10 | [t10-onboarding-and-checkpoint-recovery.md](repository-intelligence-and-archeology/t10-onboarding-and-checkpoint-recovery.md) | Deliver persistent onboarding and checkpoint recovery |
| T11 | [t11-freshness-admission.md](repository-intelligence-and-archeology/t11-freshness-admission.md) | Implement current freshness admission |
| T12 | [t12-explicit-search-and-inspection.md](repository-intelligence-and-archeology/t12-explicit-search-and-inspection.md) | Deliver bounded explicit search and evidence inspection |
| T13 | [t13-parent-recall-and-diagnostics.md](repository-intelligence-and-archeology/t13-parent-recall-and-diagnostics.md) | Add bounded parent recall and admission diagnostics |
| T14 | [t14-code-exploration-enrichment.md](repository-intelligence-and-archeology/t14-code-exploration-enrichment.md) | Enrich existing code exploration |
| T15 | [t15-assignment-limited-child-inspection.md](repository-intelligence-and-archeology/t15-assignment-limited-child-inspection.md) | Add assignment-limited child inspection |
| T16 | [t16-memory-linkage.md](repository-intelligence-and-archeology/t16-memory-linkage.md) | Link intelligence with existing memory |
| T17 | [t17-explicit-incremental-maintenance.md](repository-intelligence-and-archeology/t17-explicit-incremental-maintenance.md) | Add explicit incremental maintenance |
| T18 | [t18-automatic-maintenance-triggers.md](repository-intelligence-and-archeology/t18-automatic-maintenance-triggers.md) | Add opt-in bounded maintenance triggering |
| T19 | [t19-correction-export-and-reset.md](repository-intelligence-and-archeology/t19-correction-export-and-reset.md) | Deliver correction, suppression, export and reset |
| T20 | [t20-integrated-acceptance-and-evaluation.md](repository-intelligence-and-archeology/t20-integrated-acceptance-and-evaluation.md) | Complete integrated acceptance and measured evaluation |
| 88 blueprint | `plan88_plan.md` | Detailed implementation blueprint for conversation-native corrective turns |
| Maintenance | `maintenance-csharp-script-conversation.md` | C# scripting conversation availability and interactive automation trust |
| Maintenance | `maintenance-startup-progress.md` | Existing activity indicator during repository opening and restore |
| Maintenance | `maintenance-model-requested-delegation-only.md` | Model-requested subagent launches and parent-run mutation preparation |
| Maintenance | `maintenance-mutation-preview-reliability.md` | Current approved-file snapshots, text-anchor proposals, and accurate generation status |
| Maintenance | `maintenance-skills-management-dialog.md` | Hierarchical skill verification and enablement dialog |
| Maintenance | `maintenance-mid-tranche-replanning.md` | Implementation-requested replanning through the ordinary conversation cycle |
| Maintenance | [maintenance-current-implementation-source-evidence.md](maintenance-current-implementation-source-evidence.md) | Current implementation source evidence and bounded file-read continuations |
| Maintenance | [maintenance-direct-editing-incremental-semantics.md](maintenance-direct-editing-incremental-semantics.md) | Direct model editing with incremental advisory semantic feedback |
| Maintenance | `maintenance-test-suite-runtime-and-signal.md` | Incremental test runtime, reliability, and assertion-signal improvements |
| Maintenance | `maintenance-retire-original-tui.md` | Retire the original scrollback frontend and its product dependencies |
| Maintenance | `maintenance-semantic-refresh-readiness-and-visibility.md` | Share startup readiness and retain visible refresh activity with trigger files |
| Maintenance | `maintenance-semantic-refresh-generated-build-input-churn.md` | Ignore derived MSBuild editor-config churn without weakening semantic freshness |
| Maintenance | [maintenance-semantic-input-relevance.md](maintenance-semantic-input-relevance.md) | Shared compiler-input relevance for refresh and edit diagnostics |
| Maintenance | [maintenance-semantic-check-results-presentation.md](maintenance-semantic-check-results-presentation.md) | Show advisory checks, results, coverage and committed candidate reuse |
| Maintenance | `maintenance-model-output-coalescing.md` | Bound main-chat text batching through the shared durable event stream |
| Maintenance | [maintenance-native-transcript-hyperlinks.md](maintenance-native-transcript-hyperlinks.md) | TUIKit upgrade and native transcript hyperlinks |
| Maintenance | [maintenance-streaming-run-history-fixes.md](maintenance-streaming-run-history-fixes.md) | Streaming redaction, cancellation lifetime, selective history reads, and disabled output limits |
| Maintenance | `maintenance-semantic-validation-reconciliation.md` | Reuse proven semantic snapshots and bound validation reconciliation work |
| Maintenance | [maintenance-semantic-startup-progress.md](maintenance-semantic-startup-progress.md) | Early startup presentation and timed semantic initialization status |
| Maintenance | [maintenance-resumed-conversation-output.md](maintenance-resumed-conversation-output.md) | Replace resumed output with saved conversation at the latest exchange |
| Implementation | [repository-intelligence-as-memory.md](repository-intelligence-as-memory.md) | Repository intelligence through shared memory recall and reconciliation |
| Maintenance | [maintenance-test-audit-ci-infrastructure.md](maintenance-test-audit-ci-infrastructure.md) | Test audit source fixtures and CI evidence |
| Maintenance | [maintenance-memory-recall-audit.md](maintenance-memory-recall-audit.md) | Complete memory comparisons and current relevance |
| Maintenance | [maintenance-weighted-memory-scoring.md](maintenance-weighted-memory-scoring.md) | Three-signal scoring and measured admission |
| Maintenance | [maintenance-memory-retrieval-cleanup.md](maintenance-memory-retrieval-cleanup.md) | Baseline retrieval cleanup |
| Maintenance | [maintenance-memory-intelligence-routing.md](maintenance-memory-intelligence-routing.md) | Independent intelligence routing and situational concept eligibility |
| Maintenance | [Threadsmith-security-policy-implementation-plan.md](Threadsmith-security-policy-implementation-plan.md) | Source-aware configuration authority and session policy |
| Maintenance | [maintenance-fixed-repository-scratchpad.md](maintenance-fixed-repository-scratchpad.md) | Fixed repository scratchpad with boolean enablement |
| Maintenance | [maintenance-scratchpad-scripts.md](maintenance-scratchpad-scripts.md) | Session-scoped temporary C# scripts |
| Maintenance | [Scripting execution reference](maintenance-scripting-execution-reference.md) | On-demand scripting guidance with executable examples |
| Maintenance | [maintenance-delegation-shared-context.md](maintenance-delegation-shared-context.md) | Shared delegation handoff with focused child assignments |
| Maintenance | [maintenance-subagent-instructions-display.md](maintenance-subagent-instructions-display.md) | Show received instructions at the start of each subagent window |
| Implementation | [openrouter-provider.md](openrouter-provider.md) | Manually configured OpenRouter provider |
| Maintenance | [01-git-execution.md](01-git-execution.md) | Consolidate Git execution |
| Maintenance | [02-path-policy.md](02-path-policy.md) | Consolidate path checks |
| Maintenance | [03-bounded-skill-file-reads.md](03-bounded-skill-file-reads.md) | Share safe file reading |
| Maintenance | [04-context-snapshot-copy.md](04-context-snapshot-copy.md) | Share context snapshot copying |
| Maintenance | [05-catalog-atomic-publication.md](05-catalog-atomic-publication.md) | Share catalog file writing |
| Maintenance | [maintenance-solution-startup-performance.md](maintenance-solution-startup-performance.md) | Reduce restore, baseline, document, and watcher startup work |
| Maintenance | [maintenance-host-startup-performance.md](maintenance-host-startup-performance.md) | Reduce persistence, repository binding, and integration startup work |
| Maintenance | [maintenance-startup-parallelization.md](maintenance-startup-parallelization.md) | Run independent startup operations in parallel |
| Maintenance | [maintenance-deterministic-tests.md](maintenance-deterministic-tests.md) | Deterministic test synchronization |
| Maintenance | [maintenance-pre-edit-check-wait.md](maintenance-pre-edit-check-wait.md) | Bounded pre-edit compiler checks with asynchronous timeout fallback |
| Maintenance | [maintenance-bounded-edit-feedback.md](maintenance-bounded-edit-feedback.md) | Bounded asynchronous edit feedback with retained diagnostic recovery |
| Maintenance | [maintenance-exact-tool-invocation-limits.md](maintenance-exact-tool-invocation-limits.md) | Configurable limits for repeated exact tool invocations |
| Maintenance | [maintenance-openrouter-fallbacks-and-provider-errors.md](maintenance-openrouter-fallbacks-and-provider-errors.md) | Ordered OpenRouter fallbacks and useful failure details from all model providers |
| Maintenance | [plan-122-user-repository-policy-settings.md](plan-122-user-repository-policy-settings.md) | User-owned repository command rules, executable permissions, and file access grants |
| Maintenance | [Threadsmith.NET: Performance Implementation Plans](threadsmith-performance-implementation-plans.md) | Memory revision lookup, file-list traversal, compiler baseline reuse, and phase measurements |

## Update discipline

- Add one row when adding an implementation document.
- Do not add status, milestone assignment, prerequisite, completion, or coverage columns.
- Do not add a plan-level dependency graph here; prerequisites belong to each implementation document.
- Change milestone lifecycle status only in `milestones.md`.
- Route later behavior-preserving remediation through the Maintenance track rather than reopening completed milestone details.
