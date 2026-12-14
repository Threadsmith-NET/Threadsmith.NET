# Configuration authority

An explicit trusted `tools.allow: []` excludes all model tools, including checked Tools preferences. Omitting the key inherits the normal filter. Repository permission values are ignored silently; no migration or automatic import runs.

Threadsmith resolves application authorization separately from ordinary configuration. `DefaultPolicyEngine` and the existing mutation, fetch, MCP, hook, skill and secret validators remain the enforcement paths. This is not an OS sandbox: admitted shells, builds, tests, extensions and local servers retain the user's ambient OS authority, including access to same-user policy files and network destinations beyond typed-tool checks.

Explicitly enabling an extension at its required repository trust grants the extension disk and network access with the Threadsmith process account. Approved roots, prohibited path patterns, network tool lists, and outbound host lists govern host tools. The extension manager displays package-declared access types before load. Tool selection, repository trust, executable checks, secret admission, and operation-specific approval still apply to extension tool calls.

## Sources and presence

The [repository permissions guide](repository-permissions.md) defines configuration ownership, exact file format, source order and effective-policy behavior. Permission metadata on configuration properties drives the common loader and writer. Repository preferences are filtered before merging; repository files cannot grant authority.

Machine and user values are defaults, followed by user-owned repository choices and supported launch inputs. Explicit machine `enforced` values restrict the result. Repository permission values do not impose restrictions; no user files are automatically rewritten. Null and malformed authority values fail their owning validator; missing optional files are allowed. Explicit empty grant arrays remain distinct from absence.

## Tool timeout precedence

A general runtime timeout is a fallback, not a ceiling. Selection uses `tools.runtime.byTool`, explicit tool-specific settings (such as `tools.runProcess.defaultTimeoutSeconds`), `tools.runtime.defaults.timeoutMilliseconds`, and finally the tool's built-in default. Shorter and longer tool-specific values both override the general fallback.

Explicit machine-enforced global and per-tool ceilings still restrict the selected timeout. `run_process` also remains bounded by `tools.runProcess.maxTimeoutSeconds`; that maximum does not select its default. `-1` means unlimited where supported, but cannot bypass a finite enforced ceiling or caller cancellation.

The shared execution pipeline passes its remaining budget to process, script, MCP request, web request, and native-validation execution paths. Their inner operation timers no longer independently reapply a shorter default. Connection, startup, drain, cleanup, admission, and other independent safety limits remain separate. Direct service calls without a pipeline budget retain their own defaults.

Native validation's explicit `limits.validation.timeoutMilliseconds` remains an ordinary layered setting, including repository/session, CLI, and environment overrides. Running tests through `run_process` still uses the shell tool's settings; the host does not infer a tool identity from command text.

## Key and consumer catalog

“Narrow” below identifies settings that explicit machine enforcement can restrict. “Trusted” settings load from their declared trusted sources. Repository/session permission definitions are ignored silently. Specialized defaults and detailed field validation remain owned by the existing adapters; their definition identity is captured in the session policy and changes require restart.

| Key | Class and default | Production consumer |
| --- | --- | --- |
| `tools:allowedExecutables` | Narrow; OS shell (`powershell`/`bash`), `dotnet`, `git`; exact bare names, no paths, patterns, or controls. For `run_process`, admits the outer shell only; contained commands and scripts use command policy. Other tools retain their executable checks. | `DefaultPolicyEngine`, process invocation |
| `tools:runProcess:shellExecutable` | Ordinary selector; platform shell; cannot grant an executable | `RunProcessTool`, existing supported-shell validation |
| `tools:runProcess:requireApproval` | Legacy compatibility input; does not authorize commands or force review over an explicit command Allow | Command outcomes replace this coarse switch; independent `tools:requireApproval` remains mandatory |
| `tools:runProcess:commandPolicy` | Machine/user only; explicit rules and machine constraints govern commands; no repository, session, per-repository user, environment or CLI authority | Shared policy library, existing tool pipeline and process manager; [reference](command-policy.md) |
| `tools:runProcess:alwaysAskForUncoveredCommands` | Machine/user only; `true` by default. Machine outer enforced `false` locks the fallback off; enforced `true` cannot widen trusted `false`. No repository, session, per-repository user, environment or CLI authority. | Existing command approval flow; valid uncovered actions use `ApprovalRequiredSession`, never Always or persistent writes; [reference](command-policy.md#approval-for-uncovered-commands) |
| `tools:allow` | Narrow; absent unrestricted, explicit empty deny-all | Advertisement, `DefaultPolicyEngine`, child policy |
| `tools:deny`, `tools:requireApproval` | Union restrictions; empty | Advertisement and invocation |
| `tools:allowedNetworkHosts` | Trusted static grants default empty; explicit machine exact-host mandatory filters default unrestricted | `DefaultPolicyEngine`, fetch transport/redirect checks, manual MCP reads |
| `editableRoots` | Legacy discovery preference; does not restrict ordinary repository mutations | Source mutations use repository-contained `MutationRoots` and child assignment scope |
| `prohibitedPaths` | Union restrictions; empty | Repository discovery, typed path policy, mutation validation |
| `tools:writeFile:allowedFolders` | External export grants; compatibility default `[".inbox"]`; directory containment intersection. Empty denies external exports only. | `WriteFileTool`; repository artifacts use host-owned `MutationRoots` independently; child scope and read-only restrictions still apply |
| `scratchpad:enabled` | Boolean ordinary preference; only repository `.threadsmith/.scratchpad`, requiring a repository `.gitignore` rule; no second grant | `ScratchpadLifecycle`; separate cleanup capability retained |
| `mutation:approvalPolicy` | Defaults to `reviewAll`; repository values are ignored; trusted configuration or explicit local `/policy` choices authorize automation | `MutationApprovalPolicyService`; explicit trusted restrictions win |
| `mutation:largeDiffThreshold` | Narrow maximum; 500 changed lines | Mutation review classification |
| `tools:runtime:defaults:timeoutMilliseconds` | Narrow; -1 means unlimited, not numerically most restrictive | `ToolRuntimePolicy`, invocation timeout |
| `tools:runtime:defaults:maximumOutputBytes`, `maximumSourceConcurrency` | Narrow; no additional override (`int.MaxValue`); tool-specific defaults still apply | Runtime wrapper and source concurrency limiter |
| `tools:runtime:byTool` | Whole trusted override array; no default entries; repository permission values ignored | Runtime wrapper; tool-specific timeout overrides the ordinary fallback, while explicit machine ceilings still apply |
| `tools:parallel:enabled`, `maximumConcurrency` | Narrow AND/min; true/4 | Batch wave planning from captured policy |
| `tools:parallel:failureMode` | Ordinary; `CompleteStarted` | Existing scheduler failure handling |
| `tools:runProcess:defaultTimeoutSeconds`, `maxTimeoutSeconds` | Narrow; 30/60; effective default fits maximum | `RunProcessTool` |
| `tools:readFile:allowedFolders` | Explicit read-only roots; empty by default; trusted sources and enforced narrowing | Shared file-read policy and C# worker |
| `tools:config:csharp_script:allowed_assemblies` | Comma-separated references and imports; defaults to System.Linq, System.Collections, System.Collections.Generic, System.Text, System.Text.Json, System.Text.RegularExpressions, System.Security.Cryptography; machine enforcement narrows the list | Existing script engine and worker; only `SHA256.HashData(byte[])` is permitted for cryptography |
| `tools:config:csharp_script:assembly_config_action` | Trusted; `merge` (default) or `override`; not valid in the `enforced` block | Resolves the script assembly list before enforcement |
| `tools:config:csharp_script:timeout_ms`, `max_output_bytes`, `max_code_characters` | Narrow; 30000/65536/65536 | Script input/worker limits |
| `tools:config:csharp_script:max_assembly_name_characters`, `max_assembly_setting_characters` | Narrow; 128/4096 | Script validation |
| `webFetch:maximumUrlCharacters`, `maximumRedirects`, `timeoutSeconds` | Narrow; 2048/3/15; zero redirects supported | Immutable `WebFetchOptions` captured for fetch and redirect admission |
| `webFetch:maximumCompressedBytes`, `maximumDecodedBytes`, `maximumExtractedCharacters` | Narrow; 1048576/2097152/131072 | Transport/extraction and serialized output bound |
| `webFetch:maximumHtmlTokens`, `maximumHtmlDepth`, `maximumJsonTokens`, `maximumJsonDepth`, `maximumStringCharacters` | Narrow; 100000/128/100000/64/131072 | Existing bounded parsers |
| `webFetch:maximumScannedUserCharacters`, `maximumUserUrlCandidates`, `maximumReferences`, `referenceLifetimeSeconds` | Narrow; 32768/8/100/600 | Existing fetch reference/consent lifecycle |
| `webSearch:provider`, `nuget:advisorySources` | Trusted; existing provider defaults, no repository endpoints/credentials | Web-search and NuGet adapters |
| `mcp:profiles`, `mcp:limits`, `maximumConcurrentConnections`, `defaultDrainKillTimeoutSeconds` | Trusted; profiles empty, existing validated resource defaults, connection concurrency 4 | MCP profile loader, manager, exact schema/identity approval stores |
| `.threadsmith/extensions.json`: `discoveryDirectory`, `autoLoad`, `settings` | Repository data only; default directory `.threadsmith/extensions`, empty autoload/settings | Startup rejects requested autoload before discovery/construction; explicit load/replacement receives only its descriptor's bounded immutable string/null settings. No secret expansion or authority grant. See [extension settings](../extension-authoring/authoring-guide.md#repository-settings). |
| `hooks:handlers`, `managedGrants`, `limits` | Trusted; empty definitions/grants, existing `HookResourceLimits` defaults | Hook descriptor/managed-grant validators and coordinator |
| `hooks:repositoryHandlers` | Untrusted request; existing specialized hook checks; changes require restart | Existing hook coordinator |
| `skills:trustedSigners`, `allowlistedPackages`, `enabledSelectors`, `revokedDigests`, `deniedSkillIds`, `deniedPublishers`, `revokedSigners`, `organizationCatalogPath` | Trusted; existing empty grants/revocations and optional catalog | Existing skill catalogs and authorization/revocation stores |
| `repository:configurationBytes` | Trusted; 1 MiB | Bounded ordinary and policy input loading |
| `secretResolution:limits`, `limits:policyStores`, `context:deployedPrompts:limits` | Trusted; existing typed resource defaults | Secret resolver, policy stores, prompt loader |
| `agents:delegateAgents`, `delegation`, `queueCapacity`, `maxActiveGlobal`, `maxActivePerParent`, `shutdownTimeoutSeconds` | Trusted; existing delegation option defaults; global and per-parent concurrency limits apply to all roles | Delegation orchestration and child budget intersection |
| `tools:enabled`, `disabled`, `defaultEnabledOverrides` | Ordinary availability preferences | `ToolStateManager`; never overrides policy denial |
| `tools:config:memories`, theme/output/ranking and retrieval settings | Ordinary; existing defaults and independent memory lifecycle | Existing memory/presentation consumers; not classified wholesale as authority |

For `run_process`, the uncovered-command fallback applies only when no ordinary rule matches. Explicit denials, conflicts, argument-deny matches, analysis errors, unsupported grammar, and missing closed-set membership remain blocking. Once/Session/Deny choices use the existing exact invocation/context scope; stronger machine constraints or mandatory review can narrow them. Headless execution without an approval handler denies. The isolated `validate_command_policy` tool does not use this live fallback and still denies unmatched candidate actions.

## Binding and specialized consent

Each invocation captures one immutable snapshot with repository identity, generation and fingerprint. Reopening/rebinding resolves a new candidate; failed resolution blocks new work. Queued tools, pending mutation approval, retained repository commands, baseline validation and manual MCP reads recheck the generation before their application-controlled effect. Baseline authority is transient and is not serialized; restored or stale baselines must be recaptured. Existing cooperative cancellation remains; an already admitted OS process may retain authority after policy changes.

Child snapshots derive only from the parent and frozen assignment. Tools, trust, paths and network access narrow; read-only assignments remove write authority. Assignment scope also bounds external export grants. Parent generation changes invalidate child admission.

MCP profile/schema approval, skill identity/revocation and exact fetch consent remain separate prerequisites under the ceiling. Empty static host preauthorization does not disable existing exact user-approved fetches. Explicit machine and child host restrictions still win over consent, including redirects. Runtime revocation stores remain live. Changes to startup-scoped MCP/hook/skill/provider/secret definitions and trusted tool-runtime/parallel definitions require restart; a transition detecting changed definitions rejects execution instead of mixing adapter identities.

## Control files

Ordinary source edits and repository baselines use repository-contained mutation roots independently of legacy `editableRoots`, including the old `["src/"]` template. `container/source`, `tests`, `docs`, and `.inbox` remain eligible. Child assignments narrow mutation roots and read-only children receive none. Protected configuration/policy/secret stores, Git metadata, `prohibitedPaths`, trust, exact-diff authorization, and generation checks remain enforced. Supported repository artifact writes also use these host-owned `MutationRoots`, independently of `WriteFolders`. Child scope and existing artifact-write safety checks remain enforced. External access still requires trusted export grants.

Direct and transactional mutation routes share `AuthorityControlPathGuard`. It covers exact machine/user policy, repository config/session/provider/extension selection, secret stores, user MCP/skill approval stores and application outbound-consent/repository-trust stores, plus containing-directory operations. Prefix siblings and ordinary memory/state files remain writable within applicable grants. Existing reparse checks remain; Windows ambiguous trailing-dot/space and alternate-stream aliases are rejected. This does not eliminate hard-link or filesystem check/use races.

The coordinated settings writer compares authority keys semantically, allowing ordinary memory activation and existing exact host-hostname authorization operations. `/policy` and explicit trust choices use the existing repository-facts API, whose permission backend now routes through `RepositoryPermissionStore` and the shared settings writer. SQLite retains discovery facts only. It preserves unrelated JSON. Generic whole-file mutation is not permission to edit policy. Semantic settings updates are bounded at 16 MiB; larger files require manual edits.

Review existing explicit empty `tools:allow` lists: remove an obsolete empty filter deliberately to inherit defaults, or retain it to deny that scope. Mutation consent is separate: automatic mode requires an explicit user choice, stored in the user-owned repository permission file outside the checkout. `/policy AlwaysTrustRepo` remembers that choice across restarts and ordinary source commits; `/policy ReviewAll` revokes it. A copied repository configuration grants nothing. Explicit enforced restrictions still limit local choices; trusted defaults remain supported. Missing or corrupt consent never supplies authority. Headless operation does not grant consent implicitly. No user configuration is rewritten.

Checked-in repository settings cannot grant external writes. Supported artifacts within repository mutation scope need no folder-list grant. The compatibility default `[".inbox"]` does not limit repository writes, and `[]` denies external exports only; the active scratchpad retains its separate implicit grant. To grant an external destination, deliberately put `{"tools":{"writeFile":{"allowedFolders":[".inbox","C:/Reports"]}}}` in the designated user configuration on Windows. A local repository permission file can override this default; explicit machine enforcement and child scope still narrow access. Checked-in permission values are ignored. Use a suitable absolute path on other platforms. Do not copy unreviewed repository requests into trusted policy.

Repository-only extension autoload is disabled before executable loading because selection is not independent code authorization. Review code before using the existing explicit manual extension-loading flow; relocating selection files does not authorize autoload.

Prohibited globs use each path component's parent-directory case behavior, including nested filesystem boundaries. Bulk operations reuse directory probes for that operation only. An empty or otherwise unprobeable directory is treated case-insensitively for prohibitions; this may deny extra case variants rather than permit a bypass. These checks do not provide atomic protection against concurrent filesystem changes.

## Validation scope

Application checks do not prove OS containment or general filesystem race safety. macOS/Linux and alternative filesystem case modes require their own actual runners; Windows results cannot stand in for them.

## C# scratchpad file access

The optional `csharp_script` tool requires an active session scratchpad. Its file API reads the scratchpad and authorized repository inputs, plus explicit `tools.readFile.allowedFolders` grants from trusted permission configuration. This list defaults to empty and follows normal source validation, enforced restrictions, and child scope narrowing. `read_file` shares the same read grants; export write folders do not imply reads. Script outputs stay in the scratchpad and are deleted with the session. Python scripting is prohibited; containers are the planned future execution sandbox. See [C# scripting](csharp-scripting-execution.md) for the on-demand API reference.
