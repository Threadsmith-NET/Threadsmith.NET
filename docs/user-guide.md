# Threadsmith.NET User Guide

For reviews scoped to a hosted pull request, use the maintained review skill with a PR URL. GitHub.com and Bitbucket Cloud use one `pr_fetch` tool with configured accounts, existing Secrets and shared operation caching. See [PR review examples](code-review.md#review-a-pull-request) and [configuration and refresh](operations/pr-fetch.md). The optional `jira` tool can read a configured Jira Cloud issue description from a key or supported browse URL; see [Jira issue reads](operations/jira.md).

Threadsmith.NET is a terminal-first, .NET-native coding harness. It combines conversational assistance with host-enforced repository boundaries, trust levels, tool policy, review, transactional mutation, and validation.

This guide documents the currently implemented user-facing behavior. Features described as planned in implementation documents are not treated as available here until they ship.

## Contents

1. [Requirements and installation](#requirements-and-installation)
2. [Starting Threadsmith](#starting-threadsmith)
   - [Customizing deployed prompts](#customizing-deployed-prompts)
3. [Opening and initializing a repository](#opening-and-initializing-a-repository)
   - [Keeping the semantic workspace current](#keeping-the-semantic-workspace-current)
4. [Trust levels](#trust-levels)
5. [Using the interactive terminal](#using-the-interactive-terminal)
   - [Active-turn tool continuation compaction](#active-turn-tool-continuation-compaction)
6. [How repository changes are governed](#how-repository-changes-are-governed)
7. [Tools and tool availability](#tools-and-tool-availability)
   - [Repeated identical tool invocations](#repeated-identical-tool-invocations)
   - [Hosted pull-request retrieval](#hosted-pull-request-retrieval)
   - [Jira Cloud issue reads](#jira-cloud-issue-reads)
8. [Model providers, secrets, and reasoning](#model-providers-secrets-and-reasoning)
9. [Repository configuration](#repository-configuration)
10. [Themes and session status](#themes-and-session-status)
11. [Extensions](#extensions)
12. [Governed skills and reusable workflows](#governed-skills-and-reusable-workflows)
   - [Code reviews with five specialists](code-review.md)
13. [Headless and automated use](#headless-and-automated-use)
14. [Persistence, retention, and diagnostics](#persistence-retention-and-diagnostics)
15. [MCP connection profiles](#mcp-connection-profiles)
16. [Safety model](#safety-model)
17. [Troubleshooting](#troubleshooting)
18. [Further reference](#further-reference)

## Requirements and installation

Threadsmith can run from source or from a self-contained release artifact. Source builds require:

- .NET 11 SDK selected by `global.json` (11.0.101 or a later 11.0.1xx patch);
- PowerShell for the commands shown in this guide;
- a terminal with clipboard support for the best interactive experience;
- a model endpoint only when using a configured non-fake model profile.

Clone the repository, then restore and build it:

```powershell
git clone <repository-url> Threadsmith
Set-Location Threadsmith
dotnet restore src\Threadsmith.sln
dotnet build src\Threadsmith.sln
```

To validate the complete repository:

```powershell
dotnet test --solution src\Threadsmith.sln
```

Threadsmith uses centrally pinned dependencies and targets .NET 11. If the SDK cannot select the target framework, confirm `dotnet --version` selects 11.0.101 or a later patch in the 11.0.1xx feature band; use `dotnet --info` and `dotnet --list-sdks` to diagnose installed SDKs.

Self-contained Windows x64/ARM64 setup executables, Linux x64/ARM64 archives, and macOS Intel/Apple-silicon packages include the matching .NET runtime. Verify the release checksum and select the artifact matching the operating system and architecture. Linux archive installation refuses symbolic-link prefixes, unrelated existing launchers, and non-empty directories that lack an exact matching `.threadsmith-install-root` ownership marker; a first install may target only an absent or empty directory. See [release packaging and publication](operations/release-packaging.md) for platform commands and verification details.

## Starting Threadsmith

### Interactive terminal

From the repository you want Threadsmith to open:

```powershell
dotnet run --project C:\source\repos\Threadsmith\src\Threadsmith.App -- --tui
```

When running from the Threadsmith source tree itself, the shorter form is:

```powershell
dotnet run --project src\Threadsmith.App -- --tui
```

The first `--` ends `dotnet run` options. Arguments after it are passed to Threadsmith.

For a lower-overhead interactive launch:

```powershell
dotnet run --configuration Release --project src\Threadsmith.App -- --tui
```

### Headless request

Headless mode is the default:

```powershell
dotnet run --project src\Threadsmith.App -- "inspect this repository"
```

A headless request can also open a specific repository and solution before submitting the model turn:

```powershell
dotnet run --project src\Threadsmith.App -- --repository C:\source\my-repo --trust TrustedBuild --solution src\MyRepo.sln "explain the request pipeline"
```

Trusted-build startup becomes usable when the first project has compiler coverage. The interactive composer and headless request can proceed at `PartialCompilation` while the remaining projects warm; status may later become `FullSemantic` without another startup message. A semantic tool may wait for the projects it needs. Global searches and validation require their full scope, and code exploration discloses omitted projects. Select a supported `.csproj` with `--solution` when its reference closure is sufficient to reduce evaluation scope. `/semantic_refresh` still waits for a complete refresh attempt.

For a headless repository request, Threadsmith records a file baseline. If a .NET solution or project is selected, Threadsmith also waits for `PartialCompilation` semantic readiness before submitting the request. The headless wait reports progress and defaults to 30 seconds. For a slower solution, pass `--set:headless:semanticReadinessTimeoutSeconds=120` (a positive integer in seconds), or increase it further as needed. A timeout reports that loading was still pending; a completed load below the required confidence is reported separately. Both fail closed without submitting the request, and Ctrl+C cancels the wait. With no request, Threadsmith performs repository discovery without granting file-read trust:

```powershell
dotnet run --project src\Threadsmith.App
```

### YOLO permission bypass

`--yolo` starts the running host with a session-only permission bypass. In TUIKit, **Ctrl+Alt+Y** toggles it only while idle; requests during a turn are rejected rather than deferred. A **YOLO** label flashes at 500 ms intervals inside the lower-right composer corner. The choice survives `/new` but is never written to configuration or restored after restart/resume without an explicit new `--yolo` argument.

**Danger:** YOLO lets enabled filesystem, shell, and web tools act without their normal permission checks or approval prompts, including access to sensitive files and internal HTTP(S) services. It does not enable tools or expand an existing child's frozen assignment. The parent can create assignments without its normal filesystem permission ceiling, but child mutations stay within the assigned roots and reject symbolic-link/junction traversal. Root searches intentionally include ignored/generated directories and may perform substantially more I/O. Input/output bounds, cancellation, overwrite opt-in, stale-read protection, transaction integrity, and compiler admission for repository inputs remain. While YOLO is active, `edit_source` accepts absolute and parent-relative paths outside the repository through the existing transaction path; external endpoints receive no active-repository compiler analysis. Turning YOLO off restores repository-relative source-edit confinement. Read the [complete warning and scope](../README.md#yolo-mode-dangerous) before enabling it. Turn it off while idle to restore existing restrictions; no grants are saved by the toggle.

### Effective configuration preflight

For an isolated startup check, set the process environment variable `THREADSMITH_STATE_ROOT` to an absolute disposable directory and use a disposable repository with `--repository`. Host profile, local application data and machine configuration resolve beneath its `profile`, `local` and `machine` subdirectories. This launch-only setting cannot be supplied by repository JSON or `--set`. It does not redirect repository data or explicitly configured output paths: use disposable configuration and log paths too. With no override, normal storage locations are unchanged. An isolated profile has no saved provider credentials; startup can use the offline model without copying personal secrets.

Repository permission keys are ignored silently. Use `/policy` to set a missing local choice; saved user-owned choices survive reopen and restart. No permission import, migration warning or ownership dialog runs at startup.

For reproducible live runs, use headless `/models preflight`. It emits one JSON report (`Schema: effective-configuration/1`) and exits without submitting a request. Add `--set:headless:preflight:roles=explorer,bugReviewer` to include requested child roles. The report includes effective provider/profile IDs, reasoning, selection authority, trusted-catalog use, and any compatibility fallback. It excludes credentials and endpoints.

The same preflight gates a normal headless request whenever `headless:preflight` settings are present. Assertions under `headless:preflight:expect:<parent-or-role>` accept `providerId`, `profileId` (GUID), `reasoningLevel`, and `source`. For example, add `--set:headless:preflight:expect:parent:reasoningLevel=High` and `--set:headless:preflight:expect:explorer:source=RoleConfiguration` to your usual live command. An expectation also requests that child's report. A mismatch, unknown field/role, or unavailable model exits with code 2 before request submission; cancellation exits with 130. A passing report allows the request to continue. Assertions check effective values; they do not change selection or save preferences.

Normal configuration layers increase in priority from compiled defaults through machine, user, repository, session JSON, CLI `--set`, then `THREADSMITH_` environment variables. Active model selection has its own authority: the selection service reads persisted repository `model:providerId`, `model:profileId`, and `model:reasoningLevel` over the startup default. A generic reasoning configuration override does not replace that persisted active preference. Use the existing `/models` and `/reasoning` selection commands to change it. For children, an application pin takes precedence over a trusted `agents:roleModels` mapping, then parent inheritance, then host defaults. Role mappings use the repository-excluding trusted configuration; changing the parent does not override them.

The preflight describes startup routing for ordinary tool-using children with the configured delegation budget. Actual request size, sensitivity, tool requirements, application pins, or later model switches can change routing; normal request admission and provenance remain authoritative. No provider completion is needed for this check, though normal startup catalog/authentication initialization still occurs.

### Compiled application

Build once and run the application DLL directly:

```powershell
dotnet build src\Threadsmith.sln
dotnet src\Threadsmith.App\bin\Debug\net11.0\Threadsmith.App.dll --tui
dotnet src\Threadsmith.App\bin\Debug\net11.0\Threadsmith.App.dll "inspect this repository"
```

### Customizing deployed prompts

Every built or installed application includes a flat `prompts/` directory beside the executable. It contains the Threadsmith-authored system, phase, correction, tool, delegation, skill, provider, and model-visible result prose used by that build. Threadsmith loads this complete shipped catalog once at startup; it remains the fallback when no overrides exist.

To customize a particular repository, copy only the desired files into `~/.threadsmith/repositories/<repository-key>/prompts/<owning-project>/`. Reuse the repository folder name used by `permissions.json`; the permissions file itself is optional. For example, Execution prose belongs under `prompts/Threadsmith.Execution/`. The matching application-directory location is `repositories/<repository-key>/prompts/<owning-project>/`, beside the shipped `prompts/` folder. Overrides inside the opened repository are excluded.

For a specific model, add `models/<model-profile-guid>/` below the project directory. Use the stable lowercase hyphenated profile GUID from your model catalog or [effective configuration preflight](#effective-configuration-preflight), rather than the display name or provider model slug. Each request uses its actual receiving model, including sub-agents, fallback models, skill procedures, and context compaction.

The first present file wins: **user model → user all-model → application model → application all-model → shipped**. Copying a file into an override location authorizes its use; there are no approval prompts or activation flags. Keep its filename and placeholders intact. Restart or use `/open <repository-path>` to load override edits and deletions. Missing files fall through, and deleting a replacement restores the next fallback. Ordinary lookups and model switches use cached text; there is no watcher. An invalid selected replacement reports its path and leaves a failed repository reopen on the previous binding. Shipped defaults must still be complete and valid.

Prompt files control wording only. They cannot add or enable tools, change schemas, approve mutations, widen repository or delegated-child authority, alter trust, select models, grant network or secret access, or bypass validation. Prompt content can be sent to the selected provider and is present in explicitly enabled privileged raw-model logs, so never add secrets. Keep customizations in user overrides because upgrades replace shipped defaults instead of merging edits. See the [prompt file reference](prompt-file-reference.md) for the categorized catalog and placeholder glossary, and [deployed prompt assets](operations/prompts.md#repository-and-model-overrides) for exact paths, validation, capacity, and reload behavior.

### Startup arguments

Common arguments include:

| Argument | Purpose |
|---|---|
| `--tui` | Start the default retained TUIKit terminal. |
| `--tui=tuikit` | Explicitly start the retained TUIKit terminal. |
| `--repository <path>` | Open a repository other than the current directory. |
| `--solution <path>` | Select a solution or supported project explicitly. |
| `--resume <session-id>` | With `--tui`, restore an exact durable session before the first composer prompt. |
| `--resume-database <absolute-path>`, `--resume-artifacts <absolute-path>` | With `--resume`, pin the original durable stores; included automatically in the exit command. |
| `--trust <level>` | Request a trust level without an interactive selector. |
| `--set:<key>=<value>` | Apply a one-process configuration override. Do not use this for real secrets. |

Example:

```powershell
dotnet run --project src\Threadsmith.App -- --tui --repository C:\source\my-repo --trust TrustedRead --solution src\MyRepo.sln
```

## Opening and initializing a repository

Threadsmith uses the current directory as the repository unless `--repository` is supplied. In the interactive terminal, `/open [path]` switches repositories.

Repository discovery:

- recursively detects supported solution and project candidates;
- skips `.git`, `bin`, `obj`, inaccessible entries, and reparse-point subtrees;
- automatically selects a single candidate;
- presents an interactive numbered selector when multiple candidates exist;
- returns an ambiguity result in headless mode rather than choosing arbitrarily.

### Repositories without a .NET solution or project

Omit `--solution` when working in a non-.NET repository. If discovery finds no supported solution or project, interactive and headless sessions with at least `TrustedRead` still capture a file baseline. A count of zero is valid: Threadsmith captures files such as `.gitignore` when an edit targets them. You do not need to create a dummy project.

Ordinary text edits still require mutation permission and the usual approvals, path checks, and stale-file checks. Without a loaded project, Threadsmith skips the semantic readiness wait and does not provide Roslyn queries or automatic .NET compiler and analyzer feedback. A failed selection or load is not treated as a repository without a project.

### Remembered solution

After a successful selection, Threadsmith stores a slash-normalized repository-relative path at `solution:path` in `.threadsmith/config.json`. On a later launch:

1. an explicit `--solution` value wins and refreshes the preference;
2. a valid remembered solution loads automatically with a notification;
3. otherwise normal discovery and selection run.

If the remembered file no longer exists, Threadsmith clears the stale preference on a best-effort basis and resumes discovery. Invalid paths that escape the repository or traverse prohibited/reparse locations fail closed instead of being treated as merely stale.

The JSON representation is nested:

```json
{
  "solution": {
    "path": "src/MyRepo.sln"
  }
}
```

### Initializing an empty repository

When interactive startup finds neither `.threadsmith/` nor a supported solution/project candidate, it offers **Initialize** or **Continue without initialization**.

Initialization creates a minimal UTF-8 `.threadsmith/config.json` containing neutral defaults for solution memory and tool configuration. It:

- never overwrites existing configuration;
- uses atomic same-directory publication;
- rejects linked repository roots or configuration directories;
- does not grant trust or enable privileged tools;
- makes no source-code changes.

Declining leaves the repository unchanged.

### Keeping the semantic workspace current

After a solution or supported project is loaded, Threadsmith monitors relevant files beneath the active repository. A short bounded settling interval coalesces editor save bursts before one workspace-scoped refresh begins. An edit to an existing loaded C# document is applied incrementally when its settled path still exists and its identity and project membership remain stable, including editors that save by atomically replacing the same file. Actual document membership changes, project/solution files, build props and targets, analyzer configuration, uncertain changes, and watcher recovery use a complete semantic reload.

An externally attributed cycle prints `External changes detected; updating semantic model...` once, followed by one completion or actionable failure. TUIKit also echoes refresh start, completion, and failure as transient toasts without taking focus or changing queued-input handling. Watcher recovery instead starts with `External changes require semantic recovery; updating semantic model...` and uses the same single terminal projection. The refresh uses the same serialized console boundary as the composer, so background output does not submit, clear, or discard a draft. Compiler diagnostics may reduce the resulting semantic confidence without making refresh infrastructure fail.

The semantic update itself runs without waiting for Threadsmith to regain focus or for composer input. When the composer is empty, refresh lifecycle output automatically closes and reopens that empty prompt, so the update appears without a keypress or other console interaction. Once any draft text exists, including whitespace, lifecycle output waits until the draft is submitted, cancelled, or cleared back to empty; the refresh never submits, clears, or discards the draft. Focusing the window alone does not trigger or release semantic work. A submitted model request still waits for the already-running refresh before a run is created.

A model request submitted while relevant changes are settling or refreshing waits for the same single-flight refresh before a run identity, budget, conversation entry, model call, or tool call is created. A refresh failure leaves the workspace dirty and rejects new model requests until a later change, retry, or manual refresh establishes current state. Non-model commands such as `/help`, `/quit`, and `/semantic_refresh` remain local.

Run `/semantic_refresh` to force and await one complete refresh even when the workspace appears clean. It reports the changed-file count, duration, and resulting confidence, creates no model run, and returns a clear error if no repository and solution are bound. Cancelling the waiter does not corrupt or cancel refresh work already shared with another trigger.

A graph replacement can make the origins of source-edit diagnostics unknown. `/semantic_refresh` does not reset those origins. Use `/validation_recover` only to accept current compiler and analyzer diagnostics as a new baseline for future edits. The command requires an explicit **Yes**; **No** is the default. It creates no model run, cannot validate earlier edits, and does not establish build or test results. It reports the host result and current analysis when available.

See [Semantic refresh](operations/semantic-refresh.md) for the full command behavior, validation baseline recovery, and the exact external-edit trigger and ignore rules.

## Trust levels

Trust controls what the host may inspect or execute. It is separate from model capability, tool availability, and per-invocation approval.

| Level | User-facing effect |
|---|---|
| `UntrustedInspection` | Loads safe repository configuration and lists candidates without reading repository file content. |
| `TrustedRead` | Reads files, selects solutions/projects, inventories target frameworks, and creates text baselines. It does not execute repository build logic. |
| `TrustedBuild` | Permits restore, MSBuild evaluation, analyzers, source generators, compilation, tests, and approved build/process tools. Repository-controlled code may execute. |
| `TrustedMutation` | Adds explicitly approved repository file mutations under configured roots. |
| `FullyTrustedAutomation` | Enables the highest-trust automation capabilities, including explicitly enabled C# scripting, while hard host guardrails remain active. |

Use `/trust` for the selector or `/trust inspect`, `/trust read`, `/trust build`, `/trust mutation`, or `/trust automation` in the interactive terminal. `/trust FullyTrustedAutomation` is also accepted. Automation is the highest repository trust; it does not enable optional tools or bypass invocation policy.

Permission choices are stored under `~/.threadsmith/repositories/<name>-<path-hash>/permissions.json`. See [Repository permissions](operations/repository-permissions.md) for defaults, enforced restrictions, revocation and reload behavior. Checked-in configuration cannot authorize itself.


Persisted higher trust is read from the user-owned repository permission file. Trust is monotonic during repository use: requesting a lower level does not silently erase a persisted higher grant. To revoke or lower it, edit that local permission and reopen the repository; discovery-facts updates cannot restore the older value.

Grant `TrustedBuild` or above only to repositories whose build scripts, analyzers, generators, and tests you trust.

## Using the interactive terminal

Startup displays the Threadsmith identity, repository and solution state, effective model, trust, target frameworks, semantic confidence, and terminal mode. The composer uses `Threadsmith >`; the repository appears in the fixed footer.

Ordinary prompts and repository-change requests use the same conversation. The model can inspect source, call `edit_source`, receive advisory compiler feedback and continue implementation. An ordinary final answer ends model continuation without launching a build or tests. The model chooses when to invoke validation tools after resolving incremental compiler findings.

### Commands

While the startup modal is loading the solution and semantics, it displays a random tip every five seconds without repeating until all tips have appeared. Tips are loaded from the application's `tips.txt`, one tip per nonempty line. Use `/tips` to print the full list as bullets in the current output window; this output is local and is not added to model context.

After required startup choices, the TUI paints the startup modal before loading the selected solution/project. Status rows time the actual file snapshot capture, workspace opening/evaluation, input boundary checks, initial compilation, file monitoring, document snapshot reads, and final reconciliation. Successful rows use the theme's success role and retain their completion duration; failures and cancellation do not turn green. The playful **Reticulating Splines** item remains, with no artificial startup delay. The composer opens after the existing readiness and reconciliation checks; remaining compilation warming continues in the background.

| Command | Purpose |
|---|---|
| `/agents [<delegationId> [cancel\|cancel-child <assignmentId>]]` | List, inspect, or cancel delegation trees; use tabs to view active agents. |
| `/agents manage` or `/agents {verify\|enable\|disable} <agentId>` | Discover, verify, and control agent packages; see [agent authoring](agent-authoring.md). |
| `/auth openai-codex [login\|status\|logout]` | Manage Codex authentication. |
| `/clone` | Create and activate an independent governed copy of the current session. |
| `/code_explore_inspect {on\|off}` | Show or hide future `code_explore` output in interactive tool blocks. |
| `/code_explore_output {structured\|markdown}` | Select the session's diagnostic `code_explore` output format. |
| `/context compact` | Retired automatic fact-promotion command; model-generated active-turn compaction remains automatic. |
| `/context inspect` | Inspect the latest run's included, omitted, retrieved, stale, and reduced context. |
| `/context map` | Explain the latest actual MAIN request's context usage with ordered source sizes and aggregate category shares. |
| `/context mode` | Report the effective cross-turn conversation mode. |
| `/context mode <conversation-aware\|governed-memory\|stateless>` | Change mode for the next request. |
| `/extensions` | Open the loaded-extension checkbox dialog. |
| `/fetch-authorize <url> [redirect ...]` | Authorize an exact GET URL chain for `web_request`. |
| `/help` | Open a scrollable command/description modal. |
| `/hooks [list\|inspect\|enable\|disable\|test\|approve\|revoke\|audit]` | Open the hook checkbox dialog or manage a specific handler. |
| `/mcp [action] [profile]` | Open the connection checkbox dialog, authenticate eligible profiles, or manage capabilities and identity. See [MCP commands](operations/mcp-connections.md#lifecycle-commands). |
| `/memory remember [--type standingPreference\|situational] <text>` | Explicitly save a repository note; the default type is situational. |
| `/memory` or `/memory list` | Open the memory modal in TUIKit. Text-only lists show ordinary notes. |
| `/memory automatic` | Check [automatic memory](#automatic-memory) status and page through retained summaries. |
| `/memory automatic clear` | Ask for confirmation before clearing **all** automatic history for this repository. Ordinary notes stay intact. |
| `/memory inspect <id>` | Inspect one note with timestamps, usage, and embedding status; no vector components. |
| `/memory update <id> [--type standingPreference\|situational] <text>` | Correct the same stable ID; omitted type preserves it. `supersede` is a compatibility alias. |
| `/memory forget <id>` | Delete current memory content, search state, and usage. |
| `/memory validate` | Retired; returns migration guidance, as do old category/validity arguments. |
| `/models [status\|refresh <provider-id>]` | Select the active repository model, inspect discovery, or refresh metadata for the next startup. |
| `/new` | Checkpoint the current session and activate a fresh empty session. |
| `/open [path]` | Open or switch repositories. |
| `/policy [name\|current]` | Select or report the mutation approval policy for exact staged diffs. |
| `/quit` | Exit cleanly. |
| `/reasoning [level]` | Show or set the reasoning level supported by the active model. |
| `/resume [session-id]` | Resume an exact durable session or use the repository selector. |
| `/workload_resolver [status\|enable\|disable]` | Show or save this repository’s workload resolver preference for semantic loads. |
| `/semantic_refresh` | Force and await a complete semantic refresh without creating a model run. |
| `/validation_recover` | Confirm acceptance of current diagnostics as a new baseline for future edits. Does not validate earlier edits, builds, or tests. |
| `/skills [action]` | Inspect and manage governed skills; see [skill operations](operations/skills.md). |
| `/theme` | Select one theme in the filtered modal. |
| `/theme <id>` | Apply a theme and save it as the user-level default. |
| `/theme current` | Report the active theme. |
| `/thinking [on\|off]` | Stream future sanitized reasoning, or toggle when no argument is supplied. |
| `/tips` | Print all tips as local bullets without adding them to model context. |
| `/tools` | Browse and toggle non-essential repository tools. |
| `/toolstats [reset]` | Inspect persistent repository tool counts and durations in a horizontally scrollable table; reset all rows. See [statistics controls and limits](operations/tools.md#repository-tool-statistics). |
| `/trust [inspect\|read\|build\|mutation\|automation]` | Show or change repository trust. |


### Session goals

Use `/goal set "Describe the parser and identify its tests"` to set a goal and start work. The quotes are required. Use `\"` for a literal quote and `\\` for a literal backslash, including at the end of the goal. A single backslash before any other character stays literal. Setting another goal replaces the first. `/goal` shows the current goal; `/goal cancel` clears it. Neither command calls a model.

If you stop the turn, the goal stays active. Use `/goal` to check it, then submit `continue` as ordinary input. All three goal commands also work in the steering composer. A successful `/goal set` there resumes the same run with the new objective; it does not submit steering text. URLs in a goal use the normal inline approval path. Goals are saved immediately and survive application restarts. After `/resume <session-id>` or startup `--resume`, a writable session with an unfinished goal automatically submits one ordinary continuation without waiting for input. Normal readiness, approval, and budget checks still apply; a blocked continuation returns to the composer with the goal intact. Resumption continues the objective from restored history, not by replaying an interrupted tool call. Clones start without a goal.

A goal closes only when the assistant reports completion or you cancel the goal. Threadsmith continues within a run only when the assistant says requested work remains and it can do that work now. If completion is uncertain, a reply is interrupted or cut off, or a question requires your answer, the turn pauses and the goal remains open. Optional follow-ups do not keep completed work open. If new actionable compiler or analyzer feedback arrives during the closing reply, the worker sees it before the goal closes. If the round limit prevents that, the goal pauses. Completed and cancelled goals stay cleared after restart.

Threadsmith allows up to 10 automatic continuations requested by the worker per run by default. Set `execution:maxGoalContinuations` in `~/.threadsmith/config.json` to change the ceiling. Repository and session preferences can only lower that ceiling. A value of `0` disables automatic goal continuations. When the limit is reached, MAIN explains the pause, the goal remains active, and submitting `continue` starts a new run.

### Durable session lifecycle

`/new`, `/resume`, and `/clone` use one serialized host-owned transition boundary and require active model, tool, mutation, validation, hook, skill, and delegated work to finish or be cancelled. `/resume` lists only sessions for the currently open repository, newest first; an exact ID from another repository reports a mismatch without changing repository, trust, solution, or working directory.

A resumed session reconstructs tolerant event projections and the sanitized conversation archive, explicit repository memories, mode, persisted usage, and compatible model/reasoning selection. Resume replaces the output pane with a bounded recent window of saved user messages and assistant replies, scrolled to the latest exchange; previous output is discarded. Unavailable saved bodies receive a placeholder and omitted history is reported. Stale context inspections and provider continuation/cache handles are invalidated. A clone receives new session-local identities and independent future history; it does not duplicate live execution authority, approvals, transactions, leases, credentials, hidden reasoning, or provider transcripts. Clone output includes a copyable `/resume <source-session-id>` return command. See [Session lifecycle operations](operations/session-lifecycle.md).

### Retained TUIKit frontend (default)

Run `threadsmith --tui` for the full-screen interface; `threadsmith --tui=tuikit` is equivalent. No frontend is selected by configuration. Invalid or repeated frontend selectors fail before startup; `--tui=original` and `--tui=pretty` are rejected.

TUIKit keeps a title bar, MAIN and active-child tabs, a bordered output pane with the selected agent’s status and activity, a bordered multiline composer (normally five content rows), and a fixed repository footer. The footer shows the folder, branch/detached state, and staged/modified/untracked/conflict counts from a bounded periodic Git query. It requires at least 40 columns by 12 rows; at that minimum it retains two output rows and one editor row. Shrinking further preserves state until the terminal grows again. `tui:footer:enabled=false` hides the repository footer while agent status and accounting remain available.

Pane borders are rounded. Content has side and bottom padding; modal headings and the output status header sit flush below their top borders with a blank line beneath them. The composer has no top padding. Agent tabs have one leading space and a one-cell gap using the tab bar background; MAIN is selected even when it is the only tab. The output header starts with `Using model: (Provider Name) Model Name`, followed by reasoning effort and usage. A right-aligned `Context` bar shows the latest context percentage and capacity. `/models` lists `(Provider Name) Model Name`, sorted by provider and then model name.

Double-click MAIN's `Context` meter to open `/context map`, including while execution continues. The large native-chart modal freezes the latest prepared request, preserves your draft, and compares estimated input with provider-reported input for that request when available. Reopen the map to see reports that arrived after you opened it. Individual contributions form a flat top-to-bottom stack in model-context order: provider instructions, host policy, repository instructions, canonical native tools, phase policy, conversation history, included memories, governed state, current user input, and continuations; empty entries are omitted. The initial host-stable block is marked with `│` and ends with `└`, with a reconciled token total labeled `cache eligible`. This indicates likely reuse, while actual cache use requires provider telemetry. Larger category groups and totals remain in the right-hand summary. Mouse capture must be enabled (F12). Use arrows/PageUp/PageDown to navigate, Tab for the complete category ranking, and Esc to close. See [context usage and accounting](operations/cache-optimized-context.md#context-inspect).

In an ordinary draft, start a token with `@` to find C# source files, types, or files of any kind in the repository’s `.inbox/`. Build and test output directories are excluded from source suggestions. Use Up/Down to select a row. Type and method labels show only enough of the prefix to distinguish the visible suggestions. **Tab** or **Enter** inserts the fully qualified symbol or repository-relative file path; **Esc** dismisses the list. With a type selected, **Right Arrow** completes its name but keeps `@` active. For example, type `@ApplicationCo`, press Right Arrow, then type `.CreateAgent` and press Tab to insert the selected method signature. Types and methods come from available compiler coverage, so files may appear first. With only one compiler worker configured, completion offers files only to keep that worker available for foreground requests.

After the Git counts, the footer shows a spinner while the **@Completion Catalog** is building or refreshing. **@Completion Catalog up to date** means it reflects the latest processed file inventory and available compiler coverage, not necessarily full compilation. **@Completion Catalog limited** indicates a failed update.

Enter submits unless a suggestion is visible, in which case it only inserts the selected command or reference. TUIKit moves each committed ordinary entry into the retained transcript before clearing the composer. After required startup choices, the logo splash shows actual loading phases and elapsed times. Input and paste during startup are discarded. Successful startup phases and remembered-solution messages stay in the splash and are discarded when it closes. Warnings and failure/cancellation diagnostics remain in MAIN; ordinary input starts after loading finishes. Ctrl+Enter inserts a newline; Shift+Enter and Alt+Enter do so where the terminal distinguishes them. Ctrl+Alt+Enter submits. Editing supports grapheme/word movement, selection, multiline paste, bounded undo/redo, indentation, and submission history. Ordinary, secondary, and steering prompts keep separate drafts. During a run, Enter requests steering at a safe boundary when no suggestion is visible; double Escape cancels the run. Ctrl+C copies selected text and otherwise exits through process cancellation.

F1 opens a non-selectable key-help list; arrows or PageUp/PageDown scroll it when needed. F7 switches keyboard focus between MAIN’s composer and output. Child tabs are read-only: selecting one preserves MAIN’s draft and blocks editing, paste, completion, submission, and steering. F7 keeps output focus on a child. Ctrl+Left/Right cycles all agents only from output; the composer retains word movement. Captured mouse clicks select tabs, including overflow arrows. F2 exposes complete agent status and labels. In the transcript, arrows/PageUp/PageDown/Home/End scroll; shifted movement selects. Incoming output preserves detached scroll position. The activity row starts with an unseen-output count and follow keys, even after a run returns to the ready prompt. Press F7 then End from the composer, or End while the transcript has focus, to reveal the latest output. Ctrl+L clears the visible viewport while bounded earlier content remains reachable with Home. Ctrl+C and F6 copy visible selected text; Ctrl+C cancels the process only when nothing is selected. Ctrl+Shift+C copies the focused selection or complete draft. F8 lists validated links from retained output so Enter can copy one. F12 releases or recaptures the mouse, allowing terminal-native selection while released. Explicit application copy is limited to 64 KiB and depends on OSC 52 terminal support. Ctrl+V and Shift+Insert paste text. Ctrl+Alt+V captures an image from the OS clipboard. F9 opens the clipboard/attachment menu in the ordinary composer. Text is bounded to one MiB and capture to two seconds; terminal bracketed paste carries text only.

F3 opens the command palette when the ordinary composer is focused and contains only whitespace or a partial leading slash command. Search names and descriptions with a fuzzy query, navigate with arrows/PageUp/PageDown/Home/End, and press Enter to insert the selected canonical name. Usage and description appear below the results, with F6 to copy them. Escape or F3 closes without changing the draft; paste stays within a single-line, 256-character query.

Typing a partial slash token, such as `/rea`, shows up to six prefix suggestions. Unmodified navigation keys choose a result, Tab or Enter inserts it, and Escape dismisses only the suggestions. Acceptance never executes a command, submits input, or appends a space: add arguments and press Enter separately. Undo restores the prior draft in one step. Exact names, arguments, prose, multiline or selected text, secondary/steering prompts, other modals, transcript focus, and undersized terminals do not show suggestions. Modified Enter retains its existing behavior. Argument completion is not supported.

Selectors use centered frames and block background keys, paste, and mouse input. They filter labels while preserving stable option identities. Arrows/PageUp/PageDown/Home/End navigate, Enter selects, and Escape cancels. F2 opens complete scrollable option details, including long paths and model descriptions. F8 lists validated links from retained output; Enter copies the selected target and F2 shows the complete target. Links never execute automatically.

`/tools`, `/hooks` (also `/hooks list`), `/mcp` (also `/mcp list`), MCP tool availability, and `/extensions` use keyboard-only checkbox trees. Arrows navigate; Space applies each toggle immediately and leaves the modal open for more changes. Typing/paste filters, Backspace edits the filter, F2 shows details, and Esc/Enter closes while keeping completed changes. Group toggles affect only visible eligible members: Space disables them if any are enabled, otherwise it enables them. Batch progress shows completed and rejected counts; Esc stops after the current item finishes and keeps the tree open. Checked means tool preference enabled, hook enabled, MCP profile connected, or extension loaded. A checked tool can still be excluded by security policy, readiness or caller restrictions; its details explain policy exclusions. In particular, explicit `tools.allow: []` denies every model tool ; omit the key to restore inheritance. toggles never edit trusted policy. Hook enablement does not grant repository approval; connecting a server does not enable its tools or change startup auto-connect. Failed operations restore the reported host state. `/theme` is a single-selection modal.

In `/mcp`, select an eligible OAuth profile and press F3, then choose **Sign in / Authenticate**. Esc during authentication cancels the attempt and returns to the connection list; status refreshes afterward. Static-token profiles have no sign-in action. To change identity, use `/mcp logout <profile>` and sign in again. See [management dialogs](operations/agent-workspace.md#management-dialogs).

`/help` opens a modal with wrapped command and description columns. Up/Down, PageUp/PageDown, Home, and End scroll it; Esc closes it. It does not add help text to the output transcript.

Children receive a stable random person name plus role, such as `Shackleton · Explorer`. Each has independent output, scroll, selection, activity, effective request model/reasoning, latest context estimate/capacity, and input/cache-read/output counters. MAIN counters exclude children; aggregate session accounting is unchanged. `~` means estimated, `?` unavailable, and `+?` a known subtotal with missing usage. After resume, per-agent counters report only observations since resume; historical totals are not assigned to MAIN. Each child’s queued, running, and final status updates a named row inside MAIN’s live `delegate_agents` tool block; the terminal update is captured before the child tab disappears. The completed tool block retains final rows beneath its timer. Repeated checkpoint outcomes are deduplicated. The old delegation-GUID announcement and inspection hint are omitted; `/agents` still provides IDs for explicit inspection or cancellation.

Submitted conversation input, including slash commands, is echoed into MAIN with exactly one blank line before it. This spacing is preserved after terminal resizing.

Live tool blocks appear in the selected agent’s output pane before their operations complete. Native/extension calls use `TOOLS:` and MCP calls use `MCP:`. Concurrent calls retain independent timers and final blocks, including out-of-order completions. Short panes disclose omitted progress rows or additional running tools. `ENTER to steer; ESC-ESC to cancel` appears at the bottom of MAIN after its activity timer only during an active turn, then disappears. Live frames and hints do not accumulate in copied transcript history.

When supplied by a provider, usage adds a breakdown such as `out 2,000 (reasoning 1,200)`. Missing counts leave the display unchanged, and reported zero is shown. Reasoning is already included in output totals and cost. Cumulative reasoning is hidden if any contributing request lacks the count; F2 can still show a reported count for the latest request. This is independent of `/thinking` text visibility. F2 also shows per-request cache reads, writes, and hit percentage; see [cache reporting](operations/cache-optimized-context.md).

The retained transcript keeps up to 1024 chunks/512 KiB and visibly announces eviction. Child source and projected text additionally share a 4 MiB budget, with at most 8192 logical chunks across children. Transient display queues hold 256 fragments of at most 4096 UTF-16 units each; overflow is reported without dropping execution decisions, lifecycle, or usage. Completed child views are released. It is a view, not durable session history. Themes and `NO_COLOR` remain supported; selector markers remain visible without color.

For name configuration and full themed defaults, see [Agent workspace operations](operations/agent-workspace.md).

### Reasoning display

Reasoning is hidden by default. While a turn is active, Threadsmith shows transient `THINKING` activity and removes it before the first visible answer or terminal outcome; completed transcripts contain no host-generated `THINKING` marker. During active-turn candidate work, `COMPACTING CONTEXT` temporarily replaces `THINKING`, shows the estimated input tokens, pressure threshold, and elapsed time, then emits one bounded completion line with actual before/after/savings/status/profile/duration before `THINKING` resumes. No summary, prompt, source, or tool-result content is displayed by default. `/thinking on` enables live streaming of future sanitized reasoning chunks using the `Reasoning` semantic style. The separate `THINKING` row stays active alongside that text, including the wait after the last reasoning chunk and while the answer is buffered. `/thinking off` disables future streaming, and `/thinking` or `Ctrl+T` toggles the same in-session setting. Turning streaming off cannot remove reasoning already displayed. This does not expose credentials or raw unsanitized provider content.

### Cross-turn conversation context

Conversation continuity is bounded and host-owned. Threadsmith archives sanitized accepted user requests and visible assistant responses. When the host records a completed/failed execution outcome, it records a compact, sanitized host-authored assistant receipt with the original request, reported status, changed files, behavior summary, any recorded validation evidence, rollback availability, and final diff reference. Ordinary completion records disk effects without running validation; missing validation evidence does not mean checks passed. Archived receipts remain available to future conversation turns under the configured history policy. The JSON is historical data rather than instructions or repository memory; a failed receipt can still list changed files, so its reported status remains authoritative. Recent exchanges retain the user request and all subsequent assistant messages from the same run, including final cumulative receipts, and are ordered by completion. New clones preserve these associations under fresh run IDs; older cloned archives retain their original adjacent pairs where run associations were not preserved. Hidden reasoning, provider wire payloads, and raw tool output never enter the conversation archive. Large bodies use the content-addressed artifact store while metadata, hashes, ordering, and provenance remain durable.

- **Conversation-aware** (default): current input, bounded recent complete turns, and relevant explicitly saved repository memories.
- **Governed-memory-only**: current input plus relevant explicitly saved repository memories; no raw prior messages.
- **Stateless**: current input and current-run governed state only. Mode changes preserve the archive for later use.

The host does not promote requirements, decisions, questions, findings, or completion receipts into automatic memories. Old automatic snapshots never return through resume or clone. Ordinary transcript continuity and model-generated active-turn compaction remain available.

### Repository-scoped memory

Memories are concise notes saved in the current repository's ignored `.threadsmith/threadsmith.db`. They survive `/new`, `/resume`, clone, and restart for that repository, and are shared by its local sessions. They are not tracked by Git or shared with other repositories.

Ask Threadsmith to remember a durable preference, correction, or project detail, and the model can call the single `memories` tool. Its console block identifies the operation (`add`, `update`, `remove`, or `list`), the actual outcome, and the returned memory IDs and text. Removed notes remain visible in that operation's output. Lists report omitted entries, and failed add/update attempts label the text as requested rather than saved. Typical notes display in full beyond the ordinary 240-character tool-detail limit; an overall display bound remains in effect. Headless tool results expose the same action, outcome, and returned text in their bounded JSON preview.

You can also manage notes directly:

```text
/memory remember <text>
/memory list
/memory inspect <memory-id>
/memory update <memory-id> <replacement-text>
/memory forget <memory-id>
```

`supersede` is a compatibility alias for `update`: it now corrects the same ID rather than creating an inactive audit copy. `validate`, old category arguments, and validity filters are retired and return migration guidance. Both terminal frontends and headless commands use the same service. In TUIKit, `/memory` and `/memory list` open the memory modal. The **Preferences** and **Situational** tabs show ordinary notes. Use **Insert** to add, **Enter** or **F4** to edit, and **Delete** to remove the selected note. The third tab shows [automatic memory](#automatic-memory), with different deletion rules. `/memory inspect <id>` also shows creation/update times, inclusion count, last inclusion, and embedding identity or unavailability. Headless list output includes the entry metadata. Embedding vector components are excluded from headless JSON and terminal output.

New and updated text must fit `tools:config:memories:maximumTextCharacters` (default 2,000 characters) after sanitization and the local model's 256-token complete sequence limit, including boundary tokens. Shorten an oversized note; Threadsmith never saves full text with an embedding of only its beginning. Exact normalized duplicates return the existing ID, unchanged updates do nothing, and an update duplicating another note reports that note's ID without merging. If another caller changes a note while an update is being prepared, the update reports a conflict; inspect the current note and retry. Case and meaningful interior whitespace are preserved. Removing a note deletes current search/usage state; already transmitted context and historical conversation records remain historical.

Embedding upgrades preserve note IDs, text, content revisions, and usage history. On the next semantic lookup, vectors from an older embedding space are rebuilt locally against the current text. Notes that no longer fit the encoder remain inspectable and lexically searchable through explicit search, but cannot qualify for automatic recall; shorten them with `update` to restore semantic search. The current encoder counts four boundary tokens within its 256-token limit, leaving up to 252 content tokens.

By default, at most twenty notes are stored. Situational notes use the existing zero-to-three relevant-note context limit; standing preferences are always included when memory is enabled in a non-`Stateless` request. They bypass retrieval, reranking, and that cap, reserve required context, and cause a normal request-capacity failure if they cannot fit rather than being silently omitted. Retrieval combines SQLite lexical matches and local semantic similarity, then applies mode, sensitivity, and token budgets. Each ordinary situational candidate must have a valid compatible embedding with cosine similarity strictly above `Recall:SemanticMinimum` (default `0.47`) before ranking, reranking, and limits. Automatic history uses a separate threshold and count. Lexical evidence affects ranking only after admission; lexical and concept matches cannot bypass it. Unavailable semantic scoring returns no automatic situational memories. Standing preferences, explicit search, and reconciliation retain their existing behavior. Unrelated notes need not appear. Standing repository preferences are not echoed automatically in the output window; situational memories may still be shown. Automatic append notices use a separate idle-only setting. Standing preferences remain included in model context and available through explicit context inspection. `/context inspect` separates selection and final budget inclusion from actual-submission receipt outcomes, and reports branch contributions, the effective semantic threshold, query truncation, cache reuse, and fallback. Listing or previewing context does not count as inclusion; repeated tool rounds count once per user turn/content revision.

Memory is best-effort recall. At capacity, older/disused notes may be evicted, with the same policy for manual and model notes. Meaningful adds/corrections receive a seven-day recency window when older candidates exist; if all notes are new, the oldest can still be evicted. Put instructions that must always apply in `AGENTS.md`. Routine conversation, approvals, mutations, rollback, and completion do not automatically create ordinary notes. Repository edits do not automatically invalidate them.

#### Automatic memory

Automatic memory is **off by default**. When enabled, a separate model request can save a useful conclusion from a successful conversation turn. This sends turn content to the configured model, can add cost, and stores selected summaries locally. Use an ordinary note instead if you need to save specific wording or edit it later.

**Upgrading:** Repository Intelligence and Archeology have been removed. The old `Intelligence.Enabled` setting does not enable automatic memory, and old assertions are not imported. There is no onboarding scan or commit monitor. Ask Threadsmith directly to inspect source or Git history when you need that evidence.

##### Enable and verify

Merge this example into your **user** configuration, `~/.threadsmith/config.json` (`%USERPROFILE%\.threadsmith\config.json` on Windows). If `tools.config.memories` already exists, add only the `AutomaticMemory` property alongside `Recall` and `Reconciliation`. Do not replace your other settings. Only trusted machine, user, or environment settings control automatic memory, not the repository’s `.threadsmith/config.json`.

```json
{
  "tools": {
    "config": {
      "memories": {
        "AutomaticMemory": { "Enabled": true }
      }
    }
  }
}
```

Restart Threadsmith and run `/memory automatic`. Look for **Automatic memory: Enabled**. An empty history is normal. The command shows stored summaries, not a list of every evaluation. If it says **Disabled**, check the file location and nesting above.

##### What happens after a turn

The evaluator considers the request, mid-turn clarifications, final response, and technical concepts. It can keep **one** decision, constraint, requirement, convention, or finding per turn. For example, “We chose keyset paging because concurrent inserts shifted the results” gives a decision and its reason. “Try keyset paging” is a proposal, not an accepted decision. Most routine edits, progress updates, and test results produce no entry.

You can start typing or submit another turn immediately. Starting a turn does not cancel the previous evaluation. If the next turn finishes first, its evaluation waits in order behind the earlier one. In the active TUIKit session, watch for two separate toasts:

| What you see | What it means |
|---|---|
| **Evaluating turn for memory…** | The model is analyzing a turn now. This is not a queue indicator. It disappears when the request ends, even if nothing is saved. |
| **Automatic memory: Decision recorded** | A new summary was saved. The kind varies. No new entry means no success toast. |

`DisplayWhenIdle` controls only the extra display of the full summary, not either toast. A draft, open modal, or newer turn can suppress that display without preventing storage. Check history if you missed it.

##### Browse, edit, and forget history

1. Run `/memory` or `/memory list`. Use **Tab** or **Left/Right** to switch from **Preferences** or **Situational** to **Automatic memories**.
2. Read the status and count at the top. Entries show the original UTC completion time, kind, summary, and any concepts, newest first. With multiple pages the count is for the current page.
3. Select a summary with **Up/Down**. Scroll with **Page Up/Page Down**; scroll past a page boundary to load more. **Home** jumps to the newest entry, **End** to the oldest, and **Esc** closes the modal.
4. Press **Enter** or **F4** to edit the selected summary, or **Delete** to forget just that summary. Editing uses the same editor as ordinary memories. The original completion time, kind, and concepts stay the same; recall uses the corrected text. You can edit or forget retained summaries even when extraction is disabled. **Insert** does not add an automatic summary.
5. For text output instead, run `/memory automatic` and choose **Show older summaries** when offered, or **Done** to stop.

To clear **all** automatic history for this repository, press **F8** on the Automatic memories tab or run `/memory automatic clear`. Confirmation defaults to **No**. Clearing does not touch ordinary memories or disable future collection.

##### Recall and retention

By default, Threadsmith considers the last **14 days** from each turn’s completion and recalls up to **five** relevant summaries, newest first. It can retain the same conclusion from different turns. These are historical records, not instructions; current user directions and source take precedence. Use `/context inspect` to distinguish history that was stored from history included in a request.

Set `AutomaticMemory.Recall.MaximumResults` to `0` to keep recording without recalling. Set `AutomaticMemory.Enabled` to `false` to stop both. Restart after changes. Disabling does not erase history or stop age-based cleanup. See [automatic memory operations](operations/conversation-context.md#automatic-memory) for all settings, privacy, queue limits, and troubleshooting.

#### Ordinary memory configuration

Configure ordinary notes through machine, user, repository, session, CLI, and `THREADSMITH_` environment layering:

```json
{
  "reranking": {
    "cpuThreads": 8
  },
  "tools": {
    "config": {
      "memories": {
        "MaxNumberOfRepoMemories": 20,
        "standingPreferenceWarningThreshold": 3,
        "Recall": {
          "MaximumResults": 3,
          "SemanticMinimum": 0.47,
          "RerankerEnabled": false,
          "RerankerCandidateLimit": 8,
          "Concepts": {
            "Enabled": false,
            "CandidateLimit": 4
          },
          "Fuzzy": {
            "Enabled": false,
            "MaximumDistance": 1
          },
          "Lexical": {
            "MaximumExpansionsPerTerm": 3,
            "MaximumExpansions": 16
          }
        },
        "Reconciliation": {
          "Enabled": false,
          "SemanticMinimum": 0.47,
          "RerankerEnabled": true,
          "RerankerCandidateLimit": 20,
          "Concepts": {
            "Enabled": true,
            "CandidateLimit": 4
          },
          "Fuzzy": {
            "Enabled": false,
            "MaximumDistance": 1
          },
          "Lexical": {
            "MaximumExpansionsPerTerm": 3,
            "MaximumExpansions": 16
          }
        }
      }
    }
  }
}
```

Storage capacity must be positive; the situational context limit may be zero to disable situational retrieval and cannot effectively exceed storage capacity. A lower capacity is enforced only when the next repository bind/configuration refresh succeeds. Failed repository opens preserve the target repository's stored memories and pending memory migration. `SemanticMinimum` must be a finite double from `-1` through `1`; higher values are more selective, lower values allow weaker semantic matches, and `1` admits no semantic candidates because comparison is strict. At `1`, automatic situational recall is empty even for lexical or concept matches. Explicit search and reconciliation retain independent branch qualification. Memory configuration is captured for each operation and user turn when a repository is bound; after editing a configuration file, restart Threadsmith or reopen the repository to apply it. Changing only this threshold reranks the cached selection for the next request while reusing compatible query vectors, so it neither rebuilds vectors nor changes the embedding space. Tool enable/deny controls withhold model operations and automatic memory injection together; explicit manual management remains available. Old `context:repositoryMemory` settings are ignored with a deprecation diagnostic.

The bundled CPU encoder works locally and independently of the conversational model. If it is unavailable, writes that change text fail visibly and automatic situational recall returns no candidates with diagnostics. Explicit search and reconciliation retain their existing qualification and completeness rules. Type-only updates reuse the stored vector. A failed search index preserves readable standing preferences; if the memory database cannot be read, context assembly fails with an explicit error. Imported older manual notes remain inspectable even when too long for the encoder and can be corrected with `update`. See [conversation context operations](operations/conversation-context.md) for migration backups and recovery.

In the default `Prior` scoring mode, optional local memory reranking is enabled with `tools:config:memories:Recall:RerankerEnabled=true`. It is disabled by default, scores up to `RerankerCandidateLimit` qualified candidates (default 8, any positive count), and preserves hybrid retrieval if the cross-encoder is unavailable or a query-memory pair is truncated. Raw logits only order discovered candidates; no absolute score cutoff is applied. `reranking:cpuThreads` controls the startup CPU thread budget (default 8, any positive count). Restart for CPU changes; reopen the repository or restart after editing memory settings. See [conversation context operations](operations/conversation-context.md) for staging and configuration details. Experimental `Scoring:Mode=Weighted` requires explicit final-score admission and returns no results when scoring fails; see the operations guide before opting in. Retrieved situational notes are introduced as **Repository memories that may be helpful**, with guidance to use them only when relevant. Use `/memory remember [--type standingPreference|situational] <text>` or `/memory update <id> [--type standingPreference|situational] <text>` to set a type; omitted `remember` defaults to situational and omitted `update` preserves the type. When standing preferences after eviction exceed `standingPreferenceWarningThreshold` (default 3), startup, additions, and explicit type promotions warn that some may belong in `AGENTS.md`.

Reconciliation can interrupt both manual and model adds when a similar note exists. It is disabled by default. The collision response provides IDs, revisions and text: update the existing ID with `--expected-revision <revision>` to supersede it, or repeat the add with `--confirm-distinct-from <id>@<revision>` to confirm a separate note. An unresolved collision writes nothing. Both memory types participate. Supplied concepts can discover additional collision candidates, using `Reconciliation:Concepts` settings and complete proposed-text reranking. Per-scenario `Lexical` expansion limits and `Fuzzy` settings optionally correct unmatched memory-text query terms for both reconciliation and conversation recall, with bounded expansion that preserves exact matches. See [memory search settings](operations/conversation-context.md#reconciliation-and-concept-recall) for defaults.

Add/update also accept `--kind constraint|decision|convention|requirement|finding|unspecified` and `--concepts cancellation,async`. Omitted metadata is preserved on update; `--concepts []` clears concepts. With separately enabled concept recall and reranking, hints from native tool calls can bring relevant notes into later continuations of the same run. Optional spellfix1 handles concept typos and, through the scenario Fuzzy settings, bounded typo recovery for indexed memory text. See [reconciliation and concept recall](operations/conversation-context.md#reconciliation-and-concept-recall) for all configuration defaults, limits, syntax and calibration requirements.

#### How context optimization works

Threadsmith arranges every model request so content that changes least appears first and request-local content appears last:

1. stable host policy;
2. the applicable repository instruction bundle;
3. instructions for the current execution phase;
4. relevant explicit repository memories and complete recent user/assistant turns in chronological order;
5. current governed state and attributable evidence;
6. the current user input;
7. correlated tool calls and results appended during an otherwise unchanged multi-round request.

This layout gives providers that support exact-prefix caching the best opportunity to reuse an unchanged prefix. It does **not** weaken host behavior: tool eligibility, trust, approval, evidence, model capacity, validation, and recovery are evaluated normally whether a remote cache is used or not. Hidden reasoning is never added to later requests.

Eligible tool definitions are canonicalized into one deterministic inventory. A provider with native tool support receives that inventory through its native protocol rather than receiving a second copy in prompt text. Legacy adapters may receive one deterministic textual inventory. This avoids paying for duplicate schemas and prevents unrelated tool ordering from changing unpredictably.

During an unchanged tool round, Threadsmith freezes the assembled prefix and appends the assistant tool call plus its correlated result. It deliberately rebuilds the request when the execution phase, repository trust or policy, eligible tools, applicable instructions, conversation compaction generation, repository-memory content, selected model, or request layout changes. Rebuilding is a correctness boundary, not a cache failure.

Capacity checks use the estimated provider-wire request rather than only visible prompt text. The estimate includes structured content, native or textual tool schemas, provider framing, and the selected model's output reserve. Context reduction occurs before dispatch; a request that still cannot fit fails before contacting the provider.

##### Active-turn tool continuation compaction

Active-turn compaction keeps one long user request from repeatedly sending every earlier tool result until the active main model's context window is exhausted. It applies automatically to ordinary multi-round evidence collection and planning. It does not end the turn, ask the user to resubmit the request, change the active main model, or expose summary generation as a model-callable operation. Candidate generation can optionally use a separately configured auxiliary model profile. When an eligible host receipt remains in the current request, the model can request bounded original evidence through `read_active_turn_evidence`.

`/context compact` is retired and returns guidance; it no longer creates structured facts from completed conversation turns. Active-turn compaction is an automatic pre-sampling operation over tool continuation generated **inside the request currently running**. There is currently no user or repository setting that disables, postpones, or manually triggers the active-turn reliability boundary.

Threadsmith uses these terms:

| Term | Meaning |
|---|---|
| **Frozen context** | The initially assembled host policy, repository instructions, current user input, output contract, canonical tool inventory, and other authority-bearing context. Active-turn compaction never rewrites it. |
| **Complete group** | All sibling assistant tool-call messages produced by one model round followed by exactly one matching result for each call, in call order. An incomplete, mismatched, duplicate, or orphaned call/result set is not compactable. |
| **Delivered group** | A complete group that has already been sent verbatim to the model in a later completed request. |
| **Eligible prefix** | The oldest contiguous delivered groups that can be considered for replacement while newer groups remain exact. |
| **Source projection** | A request-only representation that replaces an older `read_file` or `code_explore` source body when a newer visible result provably contains the same exact source. Stored evidence and active groups remain unchanged. |
| **Source receipt** | A compact replacement that preserves the older call's existence and identifies its exact newer support and authorized recovery evidence. |
| **Cumulative summary** | One bounded, explicitly untrusted historical assistant message that replaces an eligible prefix. A later compaction receives the complete previous summary plus newly old raw activity and returns one updated checkpoint. |

The exact sequence is:

1. **Form and deliver a complete group.** Threadsmith buffers sibling calls and results independently, then emits every call before the matching call-ordered results. The next model request receives that group exactly. A newly completed group cannot be projected or summarized on this first delivery.
2. **Estimate before every later model request.** The host estimates the complete provider-wire input, including frozen messages, any active summary, raw continuation groups, native or textual tool schemas, and provider framing. Capacity admission separately preserves the selected profile's effective request output reserve.
3. **Compare with the pressure threshold.** The threshold is 75% of the usable selected-model input budget. The usable budget is bounded by both the host request budget and the model context window after its effective output reserve. For proactive compaction, recognized model families use an image estimate based on resized dimensions. Unknown models and hard capacity checks keep the conservative image allowance. After a summary, another optional summary waits for both the normal threshold and growth of 5% of the input budget from the post-summary estimate, capped at input capacity.
4. **Project exact duplicate source first.** At pressure, Threadsmith looks for an older `read_file` range wholly contained by a newer `read_file` range, or an older `code_explore` range wholly contained by a newer `code_explore` range. Path, raw-file SHA-256, exact sanitized delivered lines, and, for `code_explore`, workspace generation must match. The older source body becomes a compact receipt only in the prepared request; stored evidence and active groups remain intact.
5. **Rebuild and measure net savings.** The rebuilt request includes receipt text and the conditional `read_active_turn_evidence` schema. Projection activates directly only when the complete request is smaller and the result resolves the triggering pressure. Small duplicates remain raw when this fixed overhead erases the saving. Projection performs no provider call.
6. **Select only an old delivered prefix when more reduction is needed.** Threadsmith retains complete recent groups covering the newest 12,000 estimated raw continuation tokens, or all available groups when there is less history. Fixed instructions and the summary allowance do not reduce that retention target to meet the preferred request size. It always keeps at least the newest complete group, never splits a sibling group, and never selects a group that has not already been delivered verbatim. The exact selected prefix receives its own dependency-safe source projection. The model's actual input-capacity checks and emergency reduction remain separate.
7. **Prepare a bounded candidate request.** Preflight validates aggregate group, message, source, and file-list bounds and projects all candidate input from one candidate-profile-derived capacity budget. The candidate receives the required task objective and required-first acceptance intent, the complete previous active-turn summary when present, and bounded projections of the selected raw tool activity. Preflight performs no provider I/O and creates no hook, usage, call, or cost record. If the configured candidate profile prohibits sensitive input, preflight rejects it before provider I/O.
8. **Generate a Markdown checkpoint.** An actual candidate attempt uses the separately configured compaction profile when present, or the active main profile as a backward-compatible fallback. The candidate profile may identify a different model or provider and owns candidate context/reserve, maximum output, reasoning, temperature, timeout, retry, sensitivity, and pricing. Candidate requests advertise no tools, use the `Summary` workload when independently configured, set a request-specific model-output ceiling equal to 80% of the summary budget by default, and cross the normal managed before/after model-request hook boundary. They are real model requests: profile identity, reported usage, missing usage, call count, duration, and any partial usage emitted before a later failure are accounted under each attempt's unique identity. One transient retry is allowed, for at most two candidate calls.
9. **Validate the replacement.** The candidate returns a completed Markdown summary. The host validates schema, the exact cumulative source-group range, host-observed file lists, sanitization, and authority markers. It rejects empty or incomplete output, but does not convert the requested token budget into a character cutoff or reject a completed summary using an estimated output-token count. The host strips any model-emitted `Files read` or `Files changed` sections and appends its own cumulative file lists. Provider stream controls and the rebuilt request's capacity checks still apply.
10. **Build and re-estimate the replacement.** The model receives the complete prior summary on update attempts and returns one replacement checkpoint rather than an append-only delta. An optional summary must save at least 2,000 tokens in both the complete admission estimate and the pressure estimate. If newly eligible activity is smaller than this minimum, the host skips the model call. The resulting size can fall above or below the pressure threshold.
11. **Replace atomically and continue.** On success, one assistant message labeled as untrusted earlier active-turn history replaces only the selected old prefix. Newer groups and frozen context remain exact, the history rewrite generation increments, and the same user turn continues with the rebuilt provider-neutral request.

For an exact-source example, suppose an older result contains `Parser.cs` lines 1–400 and a newer result contains lines 1–500 from the same snapshot. The prepared request can retain the newer 500-line body and replace the older 400-line body with a receipt. Those 400 repeated lines are absent from the provider-bound payload. `read_active_turn_evidence` can return bounded pages of the original sanitized result from the same session, run, repository, evidence record, and tool invocation; it never rereads the current file. Partial overlap, changed snapshots, cross-tool matches, missing proof, or candidates outside the 256-item assessment remain raw.

Completed-turn receipts can also retain selected build/test/check observations and small final diffs. For example, after a build in one turn, a later question can recover its captured result without rerunning the build, including after resuming the same session. The model passes the receipt's evidence ID to `read_active_turn_evidence`, with optional line/column paging. The recovered result is historical: it does not prove the current source builds, and omitted original output cannot be recovered. Expired or missing captures are reported as unavailable. Recovery requires the intact receipt in the current request; copied IDs, cloned sessions, other repositories, child agents, and modes excluding prior history do not inherit this access.

For a summary example, suppose one request produces eight complete tool groups. Group 1 becomes eligible only after a later completed request has received it exactly; the same rule independently applies to every later group. If exact projection cannot resolve pressure, Threadsmith might replace delivered groups 1–5 with summary version 1 while retaining groups 6–8 verbatim. If the turn continues and later reaches pressure again, the candidate receives the complete version-1 summary plus the next eligible raw prefix and returns one version-2 checkpoint. The original group results are not deleted from the evidence/audit record.

Current host-owned defaults are:

| Boundary | Default behavior |
|---|---|
| Pressure trigger | 75% of the effective active-main-model input budget |
| Main output reserve | Active main profile's effective request reserve; 8,192 tokens only if no profile reserve is available |
| Newest raw retention target | 12,000 estimated tokens in complete groups, independent of the pressure threshold; at least the newest complete group remains exact |
| Summary allowance | 16,384 tokens used to calculate the requested model output budget, not an exact rendered-text limit |
| Model-written summary output | 80% of the summary budget by default; 13,107 tokens with the default 16,384-token budget |
| Minimum summary savings | 2,000 tokens for optional summaries; any positive admission reduction under capacity, retention or execution-budget pressure |
| Exact-source projection | Same-producer equal or whole-range containment for `read_file` and `code_explore`; at most 256 source candidates per assessment |
| Candidate profile | Trusted explicit profile when configured; otherwise the active main profile |
| Candidate input | Lesser of 65,536 estimated tokens and the candidate profile's available input capacity |
| Candidate source shape | At most 48 groups and 512 aggregate call/result messages |
| Candidate summary shape | One bounded Markdown checkpoint; host appends file lists |
| Task projection | Up to 4,000 objective characters and 32 required-first acceptance items, bounded to 1,000 characters each and 4,000 total characters |
| Candidate attempts | One initial call plus at most one transient retry; two calls total |
| Failure backoff | Skip candidate generation for the next two failed pressure assessments |

To select one compaction model and reasoning level for the main loop and every subagent role, put settings in machine or user configuration (`~/.threadsmith/config.json`), not repository configuration:

```json
{
  "context": {
    "activeTurnCompaction": {
      "profileId": "00000000-0000-0000-0000-000000000000",
      "reasoningLevel": "medium",
      "summaryBudgetTokens": 16384,
      "modelOutputBudgetPercent": 80
    }
  }
}
```

Replace the example GUID with an enabled profile ID from `/models`. The profile must support streaming and the `summary` workload, or have no workload restriction. It can use another provider. `reasoningLevel` is optional and defaults to the profile's reasoning; an explicit value must be supported by that profile. Invalid values fail startup. The same profile and reasoning apply to main-loop and subagent compaction, independently of `agents:roleModels` and the model doing the task. There is no separate subagent compaction-model setting.

The profile and its provider instructions resolve from the catalog without repository overrides. Candidate credentials must come from user-owned-or-higher secret providers; repository secret stores cannot supply or replace them. The request-specific generation limit is the lower of the profile's effective output reserve and the configured model-output percentage of the summary budget. With main-loop defaults, a 16,384-token summary reserve requests `13,107` output tokens. Subagent summary budgets remain under `agents:delegation:compaction:summary`; choosing a shared model does not change those budgets.

Remove or set both `profileId` and `reasoningLevel` to `null` to let each loop summarize with its own active model and reasoning. A reasoning override without a profile is rejected. These settings are resolved at startup; restart Threadsmith after changing them. Repository configuration at this path is ignored. Each task model still owns its 75% trigger and ordinary-request capacity; a smaller compaction model does not make it compact earlier. If the compaction model fails, the original history remains active; Threadsmith does not silently switch the configured compaction model.

Compaction is deliberately lossy only in the model-visible working set. It does not change current user intent, host or repository instructions, trust, tool eligibility, approvals, mutation authority, output requirements, active main model, or sensitivity policy. Tool-result groups are conservatively classified as repository-sensitive for auxiliary routing; a configured candidate profile that prohibits sensitive input fails preflight with no hook or provider call. An active-turn summary never becomes system/developer/current-user content, durable conversation memory, or repository memory. The original sanitized tool events and evidence remain under the existing audit, artifact, retention, and redaction rules. Ordinary active-turn summary checkpoints are kept in memory for the running turn.

Cancellation, hook denial, provider failure, invalid output, validation rejection, and zero-or-negative savings leave the original continuation active and start bounded backoff. If that unchanged request still fits, the turn continues with exact raw groups. If it reaches the emergency boundary, the deterministic compatibility reducer may shorten only older results that were already delivered verbatim. It never shortens a never-delivered group. If the request cannot fit without doing so, Threadsmith fails with a controlled message of the form `Tool continuation requires <tokens> input tokens but the selected model budget is <budget>.`

`/context inspect` shows the latest assessment without exposing summary or tool-result content. Its `active-turn` line reports the status; before/after input estimate; pressure threshold and maximum; main output reserve; effective/configured retention; candidate profile ID; eligible, compacted, and retained group counts; retained tokens; summary version; cumulative pruned-item count; history generation; remaining backoff; and host rationale. Status values mean:

| Status | Meaning |
|---|---|
| `Disabled` | Host composition did not provide active-turn compaction. |
| `BelowPressure` | The canonical complete request is below the pressure threshold. |
| `NoEligiblePrefix` | Pressure was reached, but no complete previously delivered prefix can be cut. |
| `Backoff` | A prior failure temporarily suppressed another candidate attempt. |
| `Completed` | A validated cumulative summary atomically replaced the reported prefix. |
| `ValidationRejected` | Candidate schema, fact, source, authority, sensitivity, range, or bound validation failed. |
| `ProviderFailure` | Candidate generation exhausted its bounded call budget or was denied at the managed provider boundary. |
| `Cancelled` | Cancellation retained the original continuation. |
| `InsufficientSavings` | A valid candidate did not reduce the rebuilt canonical request. |
| `EmergencyReduction` | The compatibility reducer shortened only older already-delivered result content. |
| `CapacityExceeded` | The request could not fit without reducing a group that had not yet been delivered exactly. |

Provider cache support and reporting vary. A successful rewrite increments a provider-neutral history generation, and compiled providers receive the complete rebuilt stateless request rather than reusing an incompatible opaque conversation identity. The unchanged stable prefix remains eligible for provider prefix caching. Threadsmith reports cache-read or cache-write tokens only when the provider supplies them; a missing counter is **unavailable**, not zero, and latency alone is never treated as proof of a cache hit.

Outside the active-turn line, `/context inspect` reports logical content tokens, provider-wire input/budget, stable-prefix tokens, tool transport, mode/source, included/omitted messages and memories, hybrid branch scores, query truncation/cache/fallback diagnostics, actual-submission receipt outcomes, and pressure reductions. Legacy conversation snapshot fields remain empty; [automatic turn summaries](#automatic-memory) are separate. Headless callers receive the same host-owned inspection projection as stable JSON.

Configure bounded cross-turn conversation budgets under `context:conversation` in `.threadsmith/config.*`; `.threadsmith/config.example` documents recent-turn, recommendation-pressure, and artifact bounds. Its `compactionPressurePercent` does not alter active-turn tool-continuation compaction, whose trigger is the host-owned 75% boundary. Invalid values fail before model invocation. See [Conversation context operations](operations/conversation-context.md) for continuity defaults, failure behavior, retention, restoration, and headless contracts. See [Cache-optimized context operations](operations/cache-optimized-context.md) for request ordering, instruction confinement, diagnostics, and provider-acceleration safety.

## How repository changes are governed

The model inspects relevant source and chooses the implementation sequence in an ordinary conversation. It calls `edit_source` with a rationale and ordered create, replace, delete, move or supported symbol-rename operations. Related changes can span several files; supporting reads are independent of the write set.

The host validates instructions, repository trust, confined paths and exact source anchors, then stages an exact diff. Existing mutation policy determines whether review is required. Review can authorize the entire diff or a valid subset. Declining an edit lets the conversation continue; a source conflict requires fresh evidence.

The host waits up to 60 seconds by default for candidate compiler and enabled analyzer tasks. Pending or obsolete pre-checks leave the edit unapplied. Zero observes only completed work. Exact syntax errors, introduced compiler errors and introduced selected warnings block admission. When origin is unknown, reported compiler findings remain conservative. Analyzer findings remain separately identified in feedback. Set `limits:semantic:editAnalysis:preEditCheckWaitMilliseconds` to change the pre-edit window. The post-edit and final feedback wait defaults to 60 seconds. [Resource limits](operations/resource-limits.md)

The model uses receipts and later diagnostics to continue edits. The model decides when to invoke build and test tools, guided to resolve incremental compiler findings first. Completing a response does not automatically run validation. Pending advisory analysis does not establish build/test success. A user may request a written plan as an ordinary response; no executable plan or plan approval is required.

Compiler feedback reports its generation, completed project coverage and omissions. Pending, obsolete or unavailable analysis omits model-facing error totals; an omitted total means unknown, not zero. The output window shows plain-text advisory coverage and error summaries, while structured analysis stays in model context. A graph refresh can temporarily obsolete earlier analysis while retaining delivery tracking for its verified replacement; error origins across graph replacement are reported as unknown.

Newer findings enter the same conversation at a provider-compatible boundary without rewriting earlier tool results. If feedback arrives during a final response, Threadsmith permits a follow-up within the configured round and budget limits and retains the earlier response so outdated claims can be corrected. At the round limit the advisory notification remains visible without another model request. The existing post-edit feedback wait observes pending compiler and enabled analyzer work before the next model request and at final completion; its configuration is independent of the pre-edit window. Model instructions require repairing errors introduced by the requested changes before finishing, or explaining a conflict with the request and asking for direction; unrelated existing errors remain outside scope.

See [conversation flow](operations/conversation-loop.md), [recovery](operations/execution-resumption.md), and [validation](architecture/validation-pipeline.md).

### Mutation approval policies

`/policy` opens a numbered selector; `/policy current` reports requested and effective modes, and `/policy <name>` selects directly. Every choice except `TrustSession` is remembered for this repository on this computer in the user-owned repository permission file, outside the checkout. Choose once; restarts and ordinary source commits do not require another automation approval. `/policy ReviewAll` revokes that local automation choice.

| Policy | Behavior |
|---|---|
| `ReviewAll` | Default. Prompt for every staged mutation set. |
| `ReviewRisky` | Auto-apply ordinary edits; prompt for moves, deletions, configuration or dependency changes, diffs over `mutation:largeDiffThreshold`, and invalid/outside-repository targets. |
| `TrustSession` | Auto-apply valid in-repository mutations until switching repositories or process exit (same-repository reload preserves it). Leaves remembered local consent untouched. |
| `AlwaysTrustRepo` | Auto-apply valid in-repository mutations using remembered local consent for this repository. |

Trust-based choices print a warning. Every policy still requires `TrustedMutation`, preserves the exact diff in events/projections, validates baseline hashes and approved roots, rejects prohibited/secret-bearing paths and `.git` metadata, and never commits, pushes, resets, cleans, or otherwise performs destructive Git operations. Build and test validation runs only when the model or user invokes the corresponding tools.

Without local consent or an explicit trusted-source opt-in, the effective default is `ReviewAll`. A repository `mutation.approvalPolicy` requests a mode; it cannot authorize automation. Existing repository-only automation requests receive a one-time local choice on interactive opening. Choosing Review All or the requested automation mode is remembered; deferring leaves Review All active. Headless opening never invents consent. Explicit trusted `ReviewAll` or `ReviewRisky` restrictions still apply, and `/policy current` shows the resulting effective mode. A persisted `trustSession` setting does not grant session trust; select it interactively. Required reviews open the normal Apply/Discard selection modal; F2 shows the staged diff and Escape declines the edit without applying it.

Optional Git-worktree isolation may be used by configured workflows, but Threadsmith does not treat Git as a transaction mechanism: governed mutation paths never stage, commit, push, reset, or clean, while shell Git commands remain subject to the configured command policy.

### Structured file lifecycle mutations

`edit_source` supports ordered `CreateFile`, `DeleteFile` and `MoveFile` instructions alongside exact text replacements. The host assigns identities and captures both move endpoints. Review shows lifecycle changes and their risk. Destination absence, source identity, approved roots, protected paths and resource bounds remain enforced. Valid create/move-then-replace chains use the preceding operation's candidate text.

Only authorized operations are applied. The writer preserves source encoding for moves and subsequent replacements, verifies final bytes, and compensates owned effects after failure. Conflicts and incomplete recovery are reported explicitly. See [mutation model](architecture/mutation-model.md).

### Cancellation, checkpoints, and resume

Cancellation before application discards private staging. After durable write intent, the host records the proven disk outcome even if the caller cancels. Retrying an effect does not repeat an established write. Unexpected or mixed endpoint identities require recovery and fence further source edits.

Historical sessions remain readable; continuing their objective uses current source in an ordinary conversation. Remaining legacy plan steps are never resumed. See [execution recovery](operations/execution-resumption.md).

### Parallel agents and isolated workers

Threadsmith starts subagents only when the model invokes `delegate_agents`. Plan approval, mutation preparation, corrections, preflight, and execution resume never launch subagents automatically. Normal implementation stays under the parent run and session model settings, with existing approval and validation controls. Requested subagents can explore code, suggest implementation approaches, or provide independent security, test, performance, and architecture reviews; conversation-delegated packages use inherited or explicit read-only workspace authority. Eligible inherited children may use explicitly declared `edit_source`, `write_file`, and `run_process` only with the caller's exact registrations and ordinary policy/approval checks. There is one delegation layer: a subagent cannot start another subagent. Child agents are asynchronous runs inside the Threadsmith process; they are never separate agent executables. Existing Git, build, test, MCP, and authorized tool processes remain tracked infrastructure and do not host an agent.

During an ordinary trusted conversation with an open semantic workspace, the model can call `delegate_agents` to fork one to five assignments by default and wait for their joined result. The tool is advertised only when a configured model can satisfy the actual child request's capability and capacity requirements; sensitive assignments repeat selection with the frozen sensitivity policy. Trusted machine/user configuration controls child admission. Each child request contains `task`, `context`, `toolAccess`, and an optional `role`:

```json
{
  "agents": [
    {
      "task": "Trace how child assignments are admitted and joined.",
      "context": "Focus on the execution scheduler and cite current repository files.",
      "toolAccess": "readOnly"
    },
    {
      "task": "Review cancellation and checkpoint behavior.",
      "context": "Identify terminal outcomes and any explicit omissions.",
      "role": "testReviewer",
      "toolAccess": "inherit"
    }
  ]
}
```

Independent assignments in one `agents` array can run concurrently, subject to configured scheduler concurrency. Separate `delegate_agents` calls run sequentially, even when the model requests them in the same response.

#### Subagent roles

Ask for subagents in ordinary conversation, for example: "Have an explorer trace cancellation, a test reviewer check its coverage, and a security reviewer inspect file access." Give each one a distinct question and the relevant files, symbols, context, and constraints. The parent model prepares the delegation request; you do not need to write the JSON yourself.

The `role` argument selects an exact, case-sensitive verified agent package ID; `explorer` is the default when omitted. The seven shipped packages below remain available, and enabled custom packages add IDs without rebuilding C#. Unknown, invalid, disabled, conflicting or differently capitalized IDs and unknown request fields are rejected.

Open `/agents manage` to discover packages from the installation, user profile, and repository. Arrows navigate, typing filters, F2 shows details, F3 → Verify verifies, and Space toggles a package or eligible filtered group. Mixed groups disable when any eligible entry is enabled, otherwise enable. Changes persist immediately; partial outcomes are reported. Esc cancels active verification or stops toggling after the current package, preserving completed changes. Text alternatives are `/agents verify <agentId>`, `/agents enable <agentId>`, and `/agents disable <agentId>`. New custom packages need explicit enablement, and changed digests need fresh approval. Bare `/agents` still lists live runs; bare `/skills` manages skills. See [agent authoring](agent-authoring.md) for the exact manifest, locations, command-word IDs, shareable repository files and separate user policy store.

The limits in this table describe inspection-only use; inherited execution and writes additionally follow the policy below, not an enum-based permission grant.

| Role | Instruction focus | Limits of an inspection-only review |
|---|---|---|
| `explorer` | Find relevant code, trace behavior and relationships, explain contracts, and answer focused questions using accessible files and evidence. Useful for learning how an unfamiliar part of the repository works. | Cannot edit the code, execute it to confirm behavior, or inspect files outside its permitted access. Source inspection is not proof of a successful runtime test. |
| `implementer` | Explicitly assign a plan only with `toolAccess:"readOnly"`, or a subset of changes and files to implement with `toolAccess:"inherit"`. Reuse existing patterns; report changes, actual validation, and limits in ASD-STE100 Simplified Technical English (STE). The parent must prevent overlapping file edits across itself and all children. | In read-only mode, produces a plan without edits or execution. Implementation requires available inherited tools and existing permissions; selecting the role grants neither. |
| `securityReviewer` | Inspect authorization, injection risks, secret handling, data exposure, and file or network access. Can explain supported risks and suggest mitigations. | Cannot run active security tests, change security settings, publish a review, or approve a change. Its review is not a guarantee that the code is secure. |
| `testReviewer` | Compare implementation behavior with existing tests. Can identify missing cases, weak assertions, and useful test improvements, or explain why inspected coverage looks sufficient. | Cannot run tests, change test files, or establish that tests passed merely by reading them. Suggested tests are proposals, not completed validation. |
| `performanceReviewer` | Inspect repeated work, allocations, I/O, concurrency waits, and resource lifetime. Can suggest improvements and measurements that would confirm a suspected problem. | Cannot run benchmarks or profilers, apply optimizations, or establish measured timings from source inspection alone. |
| `architectureReviewer` | Compare code and dependencies with applicable `AGENTS.md` instructions and architecture documents. Can review module responsibilities, dependency direction, composition, and public contracts, distinguishing documented conflicts from design preferences. | Cannot restructure the code, change architectural decisions, or approve or merge a change. Its recommendations do not create new repository rules. |
| `bugReviewer` | Compare implementation against supplied requirements, acceptance criteria, and expected behavior. Find concrete functional bugs and regressions, citing code and requirements such as Jira ticket details passed by the lead. | Cannot invent missing requirements, change files, or claim unperformed validation. |

These specialties steer ordinary delegated children through a verified package persona framed as lower-authority User content after repository Developer instructions, together with the host-selected model and eligible tools. Host-owned assignments without a package retain their legacy System amendment. They are not required checklists or answer templates. Reviewers can report that they found no supported concern, ask a question, or explain uncertainty. Any role may return prose, Markdown, code, JSON, whitespace, or an empty reply; no role fields, citation GUIDs, or response-format repair are required. Replies remain advisory, and a completed run does not certify that its answer is useful or correct.

#### Tools, responses, and model selection

`readOnly` admits eligible approval-free, non-network reads and conditional `inspect_skill`/`invoke_skill` operations, enforcing read-only policy inside every skill step. `inherit` retains eligible caller tools narrowed by package requirements. Privileged `write_file`, `edit_source`, and `run_process` each require an explicit package declaration and the exact caller registration. Required native helpers use the existing invocation-local resolver under child policy; optional tools are not automatically enabled. Trust, path, phase, approval, network, sensitivity and assignment mutation-scope checks remain effective. Model-supplied context cannot widen these boundaries. A proposed validation plan does not mean that tests ran.

Native and Claude skills run inline under the same child identity, slot, budget, evidence scope and cancellation. Skills cannot recover denied tools, parent-only consent, `pr_fetch`, or `delegate_agents`. Missing required dependencies reject before execution; the maintained `review` skill therefore remains parent-only. Child checkpoints cannot be resumed under parent authority. See [skill operations](operations/skills.md).

These restrictions apply to every ordinary package. A child cannot choose a different model, enable tools, expand its access, or change its assignment. Shipped IDs keep their existing role-model routes; custom IDs use the Explorer host classification and route. Model choices come from trusted host configuration, not persona text.

The parent waits asynchronously at the tool-call boundary while children run concurrently through the existing scheduler. The joined result carries child responses separately from host-owned delegation and assignment IDs, roles, statuses, model-selection details, usage, and any envelope omissions. Child transcripts, hidden reasoning, and provider transport payloads do not cross the join. The host stores the joined checkpoint before exposing joined responses, and monotonically revisioned persistence rejects stale progress writes that arrive after terminal state. A present response, even empty, can complete; status describes transport and join mechanics, not answer quality. Failed or cancelled transport remains unsuccessful. Successful siblings remain in a `Partial` result when another child fails.

The joined `agentId` preserves the exact package selector, while `role` remains the compatible host classification (Explorer for custom IDs). Legacy records without a package identity project their shipped role ID. Package IDs are not delegation/assignment GUIDs: use the GUIDs from bare `/agents` to inspect or cancel an individual run, including when multiple children use the same package.

The ordinary body is stored in `AgentRunOutcome.Response`. It is not parsed into findings, semantically graded, or promoted to verified parent evidence. JSON-looking replies are still ordinary responses. Legacy structured outcomes and checkpoints remain supported separately; an empty response is distinct from a missing/null legacy response.

Trusted `agents:delegation:childBudget:wallTime` can set a child deadline (disabled by default). Zero disables it, as does `agents:delegation:enforceOperationalLimits: false`. The delegation tool adds no separate timer; caller cancellation and provider settings still apply. Task and context text have no separate character caps; the complete child request must fit the selected model's context window. Delegation count, child-output, tool-argument, tool-call, correction-text, joined-output, structured-result, model-projection, detail, omission, and prepared-validation limits all use the same convention: positive values enforce that cap; zero disables that specific cap, and `enforceOperationalLimits: false` disables the configurable delegation caps together. Disabled count caps are omitted from the advertised `delegate_agents` schema instead of being replaced by compiled defaults. `maximumSummaryCharacters` controls fallback summaries for failed, cancelled, or legacy outcomes; zero or disabled operational limits preserves those summaries without clipping. Ordinary final responses are not clipped by that summary setting.

Every child has a frozen role, objective, tasks, stopping condition, contract marker and runner version, baseline, scope, model and reasoning selection, tool allow/deny set, trust ceiling, sensitivity, deadline, dependencies, and hierarchical budget. The ordinary `agent-response/1` marker imposes no body shape. Read-only children cannot receive mutation tools or mutation trust. Children receive governed evidence and applicable instructions. The host checks identity, generation, authority, cancellation, and real model capacity independently of final-response contents.

Trusted user/machine `agents:roleModels` configuration may select an existing provider, profile GUID, and optional reasoning level for each role. An application assignment pin takes precedence, then the role mapping, inherited preference, and compatible default. Each actual request is checked again; a compatible fallback and its reason remain visible. Assignments, checkpoints, and outcomes retain configured and effective provider/profile/reasoning and the selection source. Repository settings cannot change these trusted routes, including through a same-ID provider endpoint override. Changes require restart; the TUI does not edit role mappings. Legacy `agents:roleProfiles` is rejected in trusted configuration. See [models for delegated roles](operations/model-providers.md#models-for-delegated-roles).

Role keys and field names are case-sensitive; provider IDs and supported reasoning names are case-insensitive. Invalid role configuration stops startup. Only a selection from a trusted role mapping uses the repository-excluding catalog and credentials with user-owned or higher authority. Application pins, inherited preferences, and defaults use ordinary model routing, including its normal repository settings and eligible secret sources. Choosing `toolAccess: inherit` does not change model routing or trust.

#### Source editing and isolated workers

The parent and eligible inherited children apply source edits through the registered `edit_source` tool and shared edit application. Children additionally need the named package declaration, exact caller registration and assignment mutation scope; expanded rename/move effects and recovery retain the same confinement and exact-diff review. Delegation remains explicitly model-requested and subject to inherited authority, trust and the actual advertised tool surface. Worker integration, where separately supported and authorized, cannot bypass parent exact-diff review or the shared writer.

#### Subagent history and evidence

Each ordinary subagent keeps its own conversation. Its role prompt, task, supplied context, and repository instructions stay intact. Inherited evidence is delivered in full initially, then becomes eligible for summarization alongside older completed tool exchanges. The original evidence stays in the evidence store and remains available through `read_agent_evidence` when that tool is permitted. Calls and results are removed together, and at least the latest complete exchange stays verbatim. This never prescribes the format of the final answer or shares sibling histories.

Children with tool access also receive `read_agent_evidence`, a read-only lookup of results already delivered to that child. Working notes associate useful evidence IDs with findings; an `archivedEvidenceIds` index keeps the older IDs available even if a summary omits one. The lookup returns the stored sanitized result, not a fresh repository read. It cannot access another child's results, undisclosed session evidence, missing results, or stale evidence. It cannot run commands, modify files, or enlarge file/network permissions. Retrieved evidence does not create a duplicate stored result.

Structured tool results stay valid JSON when secrets are redacted, both in the child's request and in stored evidence. Redaction operates on JSON values instead of treating the enclosing document as plain text. Plain-text results remain text. Children currently return fresh `code_explore` source rather than replacing it with source back-references.

By default, subagents use the same 75% input-pressure trigger as the main loop, with no absolute token trigger. Existing explicit trigger overrides still apply; remove them or use the values below to adopt the defaults.

Configure this independently of task limits in trusted user/machine `agents:delegation:compaction` settings, then restart. Repository configuration cannot change it:

```json
{
  "agents": {
    "delegation": {
      "compaction": {
        "enabled": true,
        "triggerTokens": 0,
        "triggerPercent": 75,
        "targetTokens": 20000,
        "recentTokens": 12000,
        "minimumRoundsBetweenAttempts": 3,
        "minimumSavingsTokens": 2000,
        "summary": {
          "summaryBudgetTokens": 3000
        }
      }
    }
  }
}
```

Either trigger can start an attempt. `triggerPercent` uses the selected model's context window minus its output reserve. Set either trigger to `0` to disable it, or `enabled: false` to disable compaction altogether. `recentTokens` determines the recent raw history retained in complete exchanges; `recentTokens: 0` retains only the newest exchange. Fixed instructions and the summary allowance do not subtract from this setting. `targetTokens` remains an advisory total-size target reported in compaction diagnostics, not a retention limit; `0` leaves that advisory target unspecified. Zero spacing allows attempts at every boundary, and zero minimum savings still requires a smaller request. The default spacing for optional attempts is three rounds, including after failure. After activation, optional attempts also wait for pressure to grow by 5% of input capacity, capped at capacity. When input exceeds capacity, enabled compaction can bypass spacing, growth and the optional minimum, but must still reduce the request. These are estimated-token tuning values, not task limits or guaranteed request sizes. For example, 17,000 tokens of fixed context, a 3,000-token summary, and 12,000 tokens of recent history require about 32,000 tokens, plus metadata and whole-exchange rounding, even with a 20,000-token advisory target. The selected model's actual input capacity is still checked before a request is sent.

The same summary generator used for the parent conversation uses the global `context:activeTurnCompaction:profileId` and optional `reasoningLevel` described above. When no global profile is set, it uses the child's selected model and reasoning. Compaction never changes the model assigned to the child's task. The generator receives the complete original assignment message, including supplied context and explicit tasks, alongside the previous summary and selected older exchanges. Assignment context counts toward the compaction model's input capacity and is not clipped to the short objective's character allowance. If it cannot fit with the oldest complete exchange, the attempt is skipped and original history remains active.

Its configurable `compaction:summary` settings use `ActiveTurnCompactionPolicy`; child defaults set `summaryBudgetTokens` to 3000 and allow one provider call with no extra retry. The allowance requests 2400 output tokens by default, subject to the model's supported controls. It is not a character limit or an exact estimated-token limit on completed summaries. Empty, incomplete, invalid, unsuccessful, or insufficiently smaller candidates leave the original history active. The prefix stays unchanged between replacements. Reported summary usage, including usage received before a later failure, is included in session and child token totals; diagnostic activities record before/after estimates and the outcome. If an attempt ends before the provider sends usage, it is recorded as missing, not zero. Provider stream controls and request-capacity checks still apply even with compaction disabled.

Smaller requests are not necessarily cheaper or faster. Summaries add model calls and output, and replacing history can reduce cache reuse. Compare total input, cached and uncached input, output, elapsed time, and answer usefulness with compaction enabled and disabled. Include failed summary attempts; totals with missing usage are lower bounds, not exact savings.

Child summaries default `compaction:summary:maximumInputTokens` to `0`, meaning no additional input cap beyond the selected model's capacity. A positive value adds an optional cap. A cap too small for the oldest complete exchange can prevent compaction, so it should not be confused with the trigger or target. The parent's separate default remains 65,536 tokens. No setting can exceed the selected model's actual capacity.

#### Inspecting and cancelling subagents

Accepted children appear as person/role tabs in TUIKit. MAIN shows each child’s current status inside the live `delegate_agents` tool block, then retains final rows below its completion timer. The TUI omits automatic delegation-GUID and inspection-hint messages. Use bare `/agents` for a bounded, active-first list of delegations observed in the current interactive session; assignment IDs appear as child lifecycle events arrive. The list is a convenience index rather than durable history. Use `/agents <delegation-id>` to inspect the latest durable checkpoint. `/agents <delegation-id> cancel` requests hierarchical delegation cancellation; `/agents <delegation-id> cancel-child <assignment-id>` cancels one child and policy-declared dependents. The detailed display contains stable IDs, phase, generation, role, terminal status, effective provider/profile/reasoning, selection source and fallback reason, bounded usage, lifecycle reason, and next legal action. Final child replies return through the joined result, not as interleaved child transcripts or hidden reasoning. Persisted assignments also retain the contract marker, runner version, and configured model preference. These records support inspection; there is no automatic resume API for an interrupted delegated model loop. Further delegation starts in a new generation. Historical execution records remain inspectable; unresolved legacy writes are reconciled or fenced without resuming plan steps.

Headless callers use `GetDelegationCommand`, `CancelDelegationCommand`, and `CancelAgentAssignmentCommand` through the same dispatcher to inspect or cancel model-requested delegations. There is no direct headless delegation-start command. Configure scheduler admission under `agents` as documented in `.threadsmith/config.example` and ordinary delegation through trusted machine/user `agents:delegation` settings. Existing finite defaults and active request, tool, transport, and result-envelope controls remain distinct from response-format freedom. See [parallel-agent operations](operations/parallel-agents.md) and [`delegate_agents` under the hood](architecture/delegate-agents-tool.md).

During an active conversation on MAIN, TUIKit shows `ENTER to steer; ESC-ESC to cancel` after its activity timer at the bottom of the output pane. The hint disappears when the turn ends or pauses and is not added to the transcript. Return from a child tab to MAIN before steering. Enter creates one idempotent request and immediately acknowledges that Threadsmith is waiting for the current model/tool boundary. Pressing Enter again while the request is pending has no additional effect.

During an active run, type steering text in MAIN and press Enter to submit it once. The main conversation receives it at its next safe boundary. Press Enter with an empty draft to open `steer >`; empty submission or Escape resumes unchanged. Steering affects only the main conversation: delegated children keep running and never receive its text. While the parent awaits delegation, steering can be submitted immediately and is delivered before the parent resumes model work. Child progress remains visible. Bare `/agents` can recover delegation and assignment IDs from an empty steering prompt for inspection or explicit cancellation. If the run finishes before steering can be admitted, the submitted draft returns to the ordinary composer.

Press unmodified Escape twice within 850 ms to cooperatively cancel the active run. `Ctrl+C` remains supported. An in-flight provider or tool must still observe cancellation normally; neither shortcut fabricates mid-operation suspension. On MAIN, ordinary non-hot-key typing and multi-key paste bursts received during an active run are buffered for the next composer. This differs from startup splash input, which is discarded in TUIKit; child tabs also reject composer input.

## Tools and tool availability

### Optional clarification questions

`ask_user` defaults **off**. Open `/tools`, select Ask user, and press Space to enable it deliberately if you want the assistant to pause work for blocking answers. Press Space again to disable. It uses the common tool controls, takes effect immediately, and persists as an ordinary repository tool preference. Trusted tool policy must independently allow `ask_user`; the checkbox cannot override a policy denial. No restart or `tools:askUser:enabled` setting is needed.

The modal headed **The Assistant Has a Question** shows numbered choices plus **Other**. Arrows move focus; Space or the number selects. Selecting Other reveals its answer editor; a question without choices shows the editor directly. Digits type normally in the editor. **Enter submits** the answer; pasted text may contain newlines without submitting. For multiple questions, PgUp/PgDn navigates and Enter identifies any unanswered question before submitting the complete group. Tab changes focus; F2 shows full details. **Escape or Cancel declines** the request, sends "The user declined to answer" to the model, and resumes the conversation. Ctrl+C cancels the run separately. Audio defaults off; personal `tui:questions:audio=bell` opts into one best-effort terminal bell, and F10 mutes it for the process. Restart interrupts an unfinished question without replay. See [question bounds, settings and recovery](operations/tools.md#clarification-questions).

Permission confirmation prompts wrap within a responsive modal. F2 opens the full prompt and selected-option details; PgUp/PgDn scroll, F2 returns, and Escape denies/cancels. This includes long URL origins and paths; web query values remain hidden by the existing privacy policy.


### Availability versus invocation policy

Tool availability determines whether a tool is advertised to the model and resolvable for invocation. Invocation policy separately determines whether an available invocation is allowed, denied, or requires approval.

Repository availability uses:

```json
{
  "tools": {
    "enabled": [ "git_status", "find_references" ],
    "disabled": [ "find_implementations" ]
  }
}
```

When `enabled` is present, it is an allowlist for non-essential tools. `disabled` wins when an ID appears in both lists. Essential inspection and validation tools cannot be disabled.

Independent sibling tool calls may run concurrently after the complete model response is collected. The host derives confined resource claims from validated arguments and current repository/workspace/request state; the model cannot declare safety or choose a wave. Read/read compiled built-ins overlap only when their reviewed scheduling descriptor permits it. Approval, code/process, workflow, semantic-workspace, MCP, extension, unknown, and conflicting resource calls remain sequential. Configure `tools:parallel:enabled`, `maximumConcurrency` (1–16), and `failureMode`; see [Parallel tool execution](operations/parallel-tools.md) for metadata and scheduling details.

Use `/tools` to view enabled state, stable ID, category, source, and essential status. Selecting a non-essential entry persists the change immediately while preserving unrelated configuration. Persistence errors are reported in the terminal without ending the shell.

Loaded extension tools appear in the same catalog. Unloading an extension removes its active tools without deleting their saved preferences.

### Repeated identical tool invocations

You can configure how many times an enabled tool may be invoked with identical arguments during a single turn. This permits explicit repeats in later model responses within that turn; it does not automatically retry a tool or enable a disabled tool. Normal trust, policy, approval, cancellation, and other limits still apply to every admitted invocation.

Merge per-tool settings into your **user** `~/.threadsmith/config.json` (normally `%USERPROFILE%\.threadsmith\config.json` on Windows), then **restart Threadsmith**:

```json
{
  "tools": {
    "runtime": {
      "byTool": [
        { "toolId": "run_process", "NumberOfExactToolInvocationsPerTurn": 5 },
        { "toolId": "list_files", "NumberOfExactToolInvocationsPerTurn": 2 }
      ]
    }
  }
}
```

Preserve any existing `byTool` entries when merging this example. Use the stable tool ID shown by `/tools`; matching is case-insensitive. Built-in, MCP, and extension tools use the same per-tool setting, including colon-qualified IDs for external tools. Place it under `tools.runtime.byTool`, **not** `tools.runtime.defaults` or `tools.config`.

| Value | Meaning |
|---|---|
| Omitted | Keep the tool's declared allowance. Tools default to three total exact invocations; `run_process` defaults to ten. |
| `0` or `1` | Permit one exact invocation, not unlimited repeats. |
| Positive integer | Permit that many total accepted invocations, **including the first**. For example, `5` allows the first call plus four repeats. |

Values must be integers from `0` through `2147483647` (`Int32.MaxValue`). Negative, fractional, Boolean, empty, null, and out-of-range values are invalid. All tools default to three total exact invocations per turn, except `run_process`, which defaults to ten; skill lifecycle deduplication still applies.

For `run_process` alone, you can alternatively set `tools.runProcess.NumberOfExactToolInvocationsPerTurn` (default `10`). A `tools.runtime.byTool` entry for `run_process` takes precedence. Mandatory machine ceilings still constrain the result, and repository configuration cannot increase the allowance.

The allowance is **per tool and tracked argument string**, not a total across all calls to that tool. Concept hints do not distinguish calls where the tool treats them as hints. Threadsmith retains its existing argument normalization; this is not a general semantic comparison of equivalent JSON.

- **Identical calls in the same model response remain invalid**, regardless of the allowance. They reject the whole batch before any sibling executes or consumes allowance.
- Calls admitted before dispatch consume allowance even if execution later fails, is denied by policy, times out, or is cancelled. Rejected calls and rejected batches do not consume it.
- Once the allowance is exhausted, the model receives a rejection reporting the accepted invocation count; Threadsmith does not execute another repeat.
- Model continuations, context compaction, and steering within the active turn do not reset the count. A new execution starts fresh; child executions and skill procedures have independent histories.

See [tool runtime overrides](operations/resource-limits.md#tool-runtime-overrides) for configuration sources and related limits, and [exact tool invocation admission](operations/conversation-loop.md#exact-tool-invocation-admission) for the execution rules.

### Invocation policy

These settings narrow runtime use independently of availability:

- `tools:allow` and `tools:deny`;
- `tools:requireApproval`;
- `tools:allowedExecutables`;
- `tools:allowedNetworkHosts`.

`run_process` exposes a general `command` and optional `workingDirectory` and executes through `tools:runProcess:shellExecutable`. Enabled tools are advertised under current trust and tool allow/deny policy; execution side effects and required approval do not hide them. Execution timeouts are host-owned: `tools:runProcess:defaultTimeoutSeconds` supplies the default, runtime configuration can override it, and `tools:runProcess:maxTimeoutSeconds` plus mandatory policy ceilings bound it. The model cannot select a timeout. The host checks literal command names before any pipeline or sequence starts. The shell handles argument syntax, comma arrays, and file redirection. Valid input with no matching ordinary command rule requires exact session-only approval by default. Explicit denials, conflicts, argument-deny matches, analysis errors, unsupported grammar, and missing machine closed-set membership remain blocking. Machine/user command rules replace the old coarse `requireApproval` switch; independent mandatory tool review still applies. The outer shell must pass `tools:allowedExecutables`; commands inside it use command policy alone. Cancellation terminates the tracked process tree and results retain bounded stdout/stderr. Approved binaries retain ambient account authority: this is not an OS or network sandbox. See the [command-policy reference](operations/command-policy.md) for configuration, exact approval scopes, support limits, migration, inspection and revocation.

### Configure `run_process`: allow, deny, and approval

Configure command rules in **user** `~/.threadsmith/config.json` or **machine** `<CommonApplicationData>/Threadsmith/config.json` (`%ProgramData%\Threadsmith\config.json` on Windows). They are not repository-owned settings. On Windows the user file normally lives at `%USERPROFILE%\.threadsmith\config.json`.

There are two checks with different purposes: `tools.allowedExecutables` admits the selected shell; `tools.runProcess.commandPolicy` authorizes commands inside it. Command rules can match groups such as `Select-*`. Individual cmdlets and scripts need no duplicate executable-list entries. By default, an uncovered command uses the existing approval flow with `ApprovalRequiredSession`: Once, this session, or deny. It never offers Always and writes no persistent approval or configuration. Arrays replace inherited arrays, so preserve names needed by other configured tools when merging examples.

`tools.runProcess.alwaysAskForUncoveredCommands` defaults to `true`. Set it only in machine or user configuration, beside `commandPolicy`. Repository, session, per-repository user, environment, and CLI sources cannot set it. Set it to `false` to deny uncovered commands without a prompt. Machine outer `enforced.tools.runProcess.alwaysAskForUncoveredCommands: false` locks the fallback off; enforced `true` cannot widen a trusted `false`.

A session approval covers only the exact invocation and context, not every use of a command name. Machine constraints and mandatory tool review still apply and can narrow the choices. Headless execution without an approval handler denies the request. Isolated `validate_command_policy` checks do not use this live fallback; unmatched candidate actions still deny. See [approval for uncovered commands](operations/command-policy.md#approval-for-uncovered-commands).

For example, merge this into user `config.json` to allow a single `Get-Process` invocation through PowerShell 7 while retaining shipped Git/.NET command rules:

```json
{
  "tools": {
    "allowedExecutables": ["pwsh", "git", "dotnet"],
    "runProcess": {
      "shellExecutable": "pwsh",
      "commandPolicy": {
        "schemaVersion": 1,
        "platforms": {
          "windows": {
            "shells": {
              "pwsh": {
                "rules": [
                  {
                    "id": "allow-process-inspection",
                    "policy": "Allow",
                    "matchers": [
                      { "type": "executable", "value": "Get-Process" },
                      { "type": "exact", "fact": "CommandKind", "value": "shell-command" }
                    ]
                  }
                ]
              }
            }
          }
        }
      }
    }
  }
}
```

This permits the literal cmdlet name when no external executable of that name was resolved. Other cmdlets need matching ordinary permission or eligible uncovered-command approval. Pipelines are supported when every command passes policy. Use a group matcher to cover related cmdlets with one rule. Independent trust, tool approval, and machine restrictions still apply. An admitted cmdlet has your account's ambient authority; it is not confined by `read_file` or source-edit path permissions.

For filtering and saving CI logs, see [command groups, pipelines, and log files](operations/command-policy.md#command-groups-pipelines-and-log-files). PowerShell handles `-Context 3,6`; `>` writes a file and `>>` appends. These file operations use the shell account permissions.

The [command-policy examples](operations/command-policy.md#configuration-examples) provide complete user and machine recipes:

| Scenario | Example |
| --- | --- |
| Draft and check a policy interactively with the maintained skill | [Command-policy-authoring quick start](operations/command-policy.md#quick-start) |
| Prompt for Windows PowerShell `Get-Content` with allow for session | [Skill invocation, candidate shape, and reload steps](operations/command-policy.md#example-get-content-with-allow-for-session) |
| Allow inspection cmdlets and explicit aliases; review creation/deletion; deny selected Git arguments | [User policy and expected decisions](operations/command-policy.md#user-example-allow-inspection-review-changes-deny-selected-operations) |
| Make shipped Git/.NET rules require approval, or remove ordinary permission | [Replace, override, or disable rules](operations/command-policy.md#change-or-disable-a-shipped-rule) |
| Require approval every time, allow session-only decisions, or offer persistent exact approval | The user example exercises `ApprovalAlwaysRequired`, `ApprovalRequiredSession`, and `ApprovalRequired`; see [approval choices](operations/command-policy.md#outcomes-and-approval). |
| Prevent users from weakening a denial or approval requirement; disable `run_process` entirely | [Machine enforcement](operations/command-policy.md#machine-example-mandatory-denial-and-per-invocation-review) |
| Allow only commands belonging to an administrator-selected set | [Machine closed set](operations/command-policy.md#machine-example-require-membership-in-a-closed-set) |
| Limit a cmdlet rule to a working directory | [Directory matcher and its limits](operations/command-policy.md#limit-a-cmdlet-rule-by-working-directory) |
| Configure `cmd`, Windows PowerShell, Bash, sh, or zsh | [Shell-specific profiles](operations/command-policy.md#cmd-windows-powershell-and-unix-shells) |

`Allow` removes command-policy approval only. `AlwaysDeny`, machine constraints, argument-deny matches, and unsupported syntax cannot be overridden by approving a prompt. Do not add a contradictory rule and expect its order in JSON to give it priority; use the documented rule IDs and `overrides` behavior.

After changing startup settings such as the shell or executable ceiling, restart. For command-policy-only edits, wait until idle and run `/command-policy pwsh reload`, then `/command-policy pwsh inspect`. Replace `pwsh` with the actual shell key. Invalid reload fails closed; correct the file and reload again. See [apply and diagnose changes](operations/command-policy.md#apply-and-diagnose-changes) for the verification and saved-approval workflow.

### Built-in tools

For `list_files` and `search`, the optional `path` is relative to the repository. Omitting it, passing `null`, an empty or whitespace-only string, or `"."` selects the repository root. This works the same way for the main agent and subagents, without granting access outside their approved roots or to prohibited files. `read_file` still needs a nonblank file path, and `search` still needs a nonblank query.

The catalog includes repository listing/reading/search, typed local Git inspection, normalized .NET inventory, semantic symbol/reference/implementation discovery, controlled process execution, current date/time, optional governed Jira issue reads, and other host-governed capabilities. Recursive repository listing and text search skip prohibited/reparse-point descendants; installed releases include a RID-matched ripgrep executable and use it through a bounded `rg` fast path for whole-repository literal text searches, respecting repository ignore files while including relevant hidden files. Source-development launches prefer the same app-local `tools/rg(.exe)` layout and may use an `rg` found on `PATH` when no staged payload exists. Regex searches, narrowed globs, configured prohibited-path boundaries, unavailable ripgrep, or a failed native invocation use the confined managed scanner. Search prunes `.git`, `bin`, `obj`, SQLite databases (including `.threadsmith/threadsmith.db`), and oversized files as applicable; files that become locked, inaccessible, or unavailable are skipped without aborting the managed scan. Results and native output remain bounded. On Windows these tools also skip reserved DOS device-name entries such as `nul` so one unopenable path cannot abort the remaining inspection. Use `code_explore` when natural-language C# questions, exact C# symbols, stable symbol IDs, or repository-relative C# paths should return current source or safe current-context back-references, compiler-proven flow among named anchors, dispatch branches, or compact impact context; use granular semantic tools for exact follow-up; use `search` for exact text and regular expressions.

The typed Git tools are `git_diff`, `git_log`, `git_show`, `git_blame`, and `git_compare_branches`. They accept closed modes and validated revision tokens, treat path filters as literal repository-relative data after `--`, preserve unusual filenames through NUL-delimited normalization, classify blobs before text decoding, disable pagers/color/external diff and text-conversion behavior, perform no remote access, and truthfully report bounded commits, paths, lines, patches, bytes, and execution time. The model-facing `git_diff` and `git_show` contracts use only an optional `paths` array with at most 64 entries; a one-item array retains existing single-file behavior. `git_diff` supports working-tree, staged, root/ordinary commit, direct-range, and merge-base comparisons. Branch comparison reports its merge base, ahead/behind counts, and normalized changed paths. Git is evaluated by executable policy, and recursive evidence omits descendants outside approved roots or matching prohibited paths.

`dotnet_inventory` projects the authoritative selected loaded semantic workspace into deterministic solution/project, TFM, project-reference, package-reference, central-version-source, and test-project results. It returns every loaded project and every direct package reference, plus all centrally pinned package IDs in the root `Directory.Packages.props`, including unused pins. Caller-supplied path text cannot replace selected-solution provenance. It reports semantic confidence and omissions; degraded or absent workspace state is not presented as complete evaluation. Every selected solution, loaded project, and `Directory.Packages.props` metadata access is confined by approved-root, prohibited-path, and reparse-point policy before bounded reads; inventory never restores packages or queries latest available versions. An output that exceeds the tool transport bound fails explicitly rather than silently dropping packages.

All typed Git tools require `TrustedRead`, use the central availability/invocation policy and evidence pipeline, and return the same normalized JSON through interactive and headless model turns.

The .NET health and validation catalog includes `nuget_health`, `dotnet_build`, `dotnet_analyzers`, `dotnet_format_check`, `diagnostic_query`, `test_discover`, and `test_run_targeted`. These are distinct typed operations rather than argument routers. They accept only host-defined target, configuration, framework, limit, query, and identity fields; no arbitrary MSBuild property, logger, response file, adapter, runsettings, environment, command, or filter expression is accepted.

`nuget_health` reads bounded existing `obj/project.assets.json` data to distinguish direct and transitive resolved dependencies without restoring. Offline results report asset freshness, completeness, and omissions. Configured-source mode runs separate bounded vulnerable, deprecated, and outdated queries against HTTPS sources supplied only by trusted machine/user configuration; source hosts must also pass invocation network policy. Optional private sources pair a bounded source name and username with a logical `secrets:` reference. Private-source credentials require `UserOwned` source trust, so repository values are ineligible. The value is resolved only at the final process boundary into the NuGet child environment; the generated temporary NuGet configuration contains source names/URIs but no credential and is deleted after use. Credentials never enter arguments, normalized results, or provenance. The tool never adds, removes, updates, restores, or writes package state.

`dotnet_build` and `dotnet_analyzers` require `TrustedBuild`, execute through the tracked process manager, use closed Debug/Release and validated TFM scopes, always pass `--no-restore`, and normalize diagnostics. Both tools default to a 15-minute execution timeout; explicit tool-runtime or validation timeout configuration and mandatory session-policy ceilings still apply. `dotnet_format_check` uses `dotnet format --verify-no-changes --no-restore`; it reports drift but never applies formatting. Applying formatting remains a normal approved transactional mutation with exact-diff review.

`diagnostic_query` pages the bounded process-local exploratory index by invocation/run, project, file, code, severity, compiler/analyzer origin, and baseline class. Its optional model-facing `runId` is a UUID string and retains historical filtering. `test_discover` enumerates one confined supported test project without restore/build, derives host-issued repository-bound identities, and can narrow results by exact namespace, class, method, or available trait metadata. `test_run_targeted` accepts the returned identity as a direct string, rechecks its project against current path policy, and generates an exact effective filter. Unknown, cross-repository, expired, or ambiguous identities fail closed.

Every result from these exploratory .NET tools is labeled `Exploratory`. These tools cannot replace, overwrite, or satisfy authoritative baseline, affected-project, test-selection, acceptance, or correction evidence. Process cancellation kills the tracked tree; output, dependencies, advisories, diagnostics, tests, time, and pagination are bounded. Interactive and headless turns use the same registry and normalized results.

#### `code_explore`: task-sufficient C# exploration

Use `code_explore` when a question is primarily about **how loaded C# code is structured or behaves** and the answer needs current source, semantic identity, flow, impact, or nearby prompt/configuration context. It is the high-level semantic exploration tool: it often replaces a manual sequence of `find_symbol` → `find_references`/`call_hierarchy` → `read_file` → `search` for ordinary code-understanding turns.

For the host-side declaration catalog, retrieval, ranking, graph, source-allocation, continuation, and output-fitting design, see [`docs/architecture/code-explore-tool.md`](architecture/code-explore-tool.md).

Good fits include:

- “How does this request reach the response builder?”
- “Show the source for this exact type, overload, or stable symbol ID.”
- “What declaration is at `src/Foo.cs` line 42?”
- “How do these two named methods connect?”
- “What callers/projects/tests look affected if this method changes?”
- “This C# method loads a prompt/config/resource; include the checked-in artifact that explains the behavior.”
- “I know the feature words but not the exact symbol names; find the likely compiler-known declarations.”

`code_explore` requires an opened repository at `TrustedBuild` with a semantic workspace loaded to at least partial compilation. Headless repository requests wait for semantic readiness before submitting a model request and fail closed instead of advertising unusable semantic tools when readiness is too low.

The model-facing schema is intentionally strict and minimal: required `query` plus optional `maxFiles`. Unknown fields are rejected. Users and models do not pass separate mode, path-anchor, artifact-anchor, traversal-depth, graph-size, source-limit, artifact-limit, timeout, digest, workspace-generation, or cursor fields; the host owns those controls.

Use the `query` text for:

- **Natural-language C# questions** — ordinary words are tokenized into bounded identifiers, qualified names, path-like spans, and ranking terms.
- **Exact C# symbols** — simple names, qualified names, overload-like signatures, or stable symbol IDs returned by earlier semantic tools.
- **Repository-relative `.cs` paths** — include the path, and optionally a line or line-range description, in the query text rather than as a separate argument.
- **Focused code terms** — feature words, type/member names, or nearby phrases when the exact symbol is unknown.
- **Host-issued continuation cursors** — paste the entire `code_explore:continue:...` value from a Markdown follow-up target as the next `query` to replay exact source, artifact, or impact continuation identity.

When a question names C# files, `code_explore` resolves those files individually instead of substituting loosely related declarations. A bare filename can identify a unique file in the loaded workspace; duplicate names return path alternatives. A missing name is a coverage gap, not proof that the file is absent from the repository. Use file listing to locate it, then read it directly or provide its repository-relative path. An exact path outside the loaded project can return permitted source without claiming compiler-backed symbol identity.


Configure operational limits under `tools:codeExplore` and restart. Positive values enforce a cap; zero disables it; negatives are rejected. `enforceOperationalLimits: false` disables these tool caps while preserving actual model capacity, caller cancellation, path policy and source identity checks. Main agents and subagents use the same settings with their own visibility and model capacity. An omitted/nonpositive `maxFiles` hint uses the configured default; a positive hint narrows the enabled file cap.

The `limits` object controls file/anchor counts, source and artifact allowances, flow/impact counts and the semantic query timeout. `outerTimeoutMilliseconds` controls the central tool timer; zero disables either timer without disabling cancellation. `maximumCurrentSourceFileBytes`, `maximumResultBytes`, `maximumMarkdownBytes`, presentation/continuation limits and discovery/inventory settings control their respective downstream consumers. Raising a source allowance does not disable a separately enabled output cap. See the full configuration-to-consumer inventory in the [code exploration implementation guide](architecture/code-explore-tool.md#operational-configuration-and-consumers) and the shipped configuration example.

`adaptiveSizingEnabled: false` keeps configured source/output allowances without repository-scale reductions. When enabled, `tiny`, `small`, `medium`, `large`, and `veryLarge` provide configurable `maximumFiles`, `maximumSourceCharacters`, `maximumPerFileSourceCharacters`, `maximumMarkdownBytes`, `recommendedFollowUpCount`, and `presentationVerbosity` defaults. Zero disables an individual tier cap, and a tier cannot restore a disabled controlling cap. Follow-up counts are display advice, not task limits.

A model-provided `maxFiles` hint narrows the file count without disabling adaptive source defaults. Older versions could accidentally skip source adaptation when the hint differed from eight. To retain the configured base source allowances, set `adaptiveSizingEnabled: false`; operational and model-capacity limits still apply.

Source allocation reuses space left by small, already-visible or unavailable sections and unused source-bearing file slots. A nearby declaration or small file completes when remaining total/per-file space permits. Exact short ranges and useful partial code remain available; incomplete output carries precise continuation ranges. Artifact allowances remain separate.

The host derives the internal exploration emphasis from the query and resolved anchors. Dependency, caller, affected-project, blast-radius, or test-impact wording derives the internal impact path so single-symbol questions such as “what depends on Foo?” return caller/project/test evidence without a model-visible `mode` field. Call-flow evidence appears when the resolved question supports a bounded compiler-proven path; broad tool-capability and structural-survey questions do not receive unsolicited flow or blast-radius sections.

The default model-visible result is concise Markdown. It includes an exploration heading, relevant symbol/file count, blast-radius or call-flow evidence when relevant, grouped line-numbered current source or precise current-context back-references, associated artifacts when useful, bounded artifact completeness/omission notes, a kind-diverse set of follow-up targets with pasteable retry query cursors when truncation occurs, and bounded omissions. Blast-radius Markdown shows returned/total counts plus representative callers, implementations, projects, and tests. Before terminal model bounding, host totals and omission state remain in the structured result, but progressive bounding may remove individual impact items and follow-up targets. The structured result and rendered Markdown share the selected-model byte ceiling; if the final Markdown still exceeds it, Threadsmith closes any open code fence and replaces the remaining tail with an explicit output note. At the 1 KiB terminal envelope, the structured projection may retain only workspace generation, confidence, conservative incomplete coverage, and, when it fits, a bounded top-level omission. Candidate-ranking tables, allocation summaries, adaptive-budget details, file/range SHA-256 digests, workspace generation values, emitted-range records, and other audit metadata remain available through diagnostic/structured projections only while they fit.

Natural-language discovery is deterministic and Roslyn-backed. Query text is inert data: it is never executed, provider-reranked, embedded, or treated as an unbounded repository text search. Ranking favors exact/pinned evidence, qualified names, distinctive identifiers, multi-term/co-located structure, graph connectivity, and explicit generated/test focus over isolated common-word collisions. If the result is ambiguous or incomplete, it reports alternatives, omissions, and continuation targets rather than silently guessing.

`code_explore` can also return **associated non-C# artifacts** as a separate supplement to the C# semantic spine. Automatic discovery keeps relationships proven by selected C# source, including repository-relative literals, logical prompt/configuration names, and bounded exact-name matches. Roslyn additional documents, analyzer configuration documents, loaded project metadata files, and bounded textual project item/resource references are added only when artifact/configuration evidence is explicitly requested or a host-issued artifact continuation enables them. The same physical project artifact is emitted once even when several selected projects load it. Markdown labels returned artifacts with their relationship, evidence strength, origin C# source, content excerpt when available, and deduplicated omission/completeness notes when content is absent or truncated; the authoritative structured result also carries media kind, current digest, line range, completeness, and replay metadata. Raw project-file item text is marked as weaker textual inference when item conditions/imports/removes have not been evaluated. Prompt templates, JSON/YAML configuration, XML/resx/project metadata, Markdown, schemas, and text templates remain untrusted repository data: Threadsmith never executes, evaluates, imports, renders, expands external entities, or grants authority from their contents.

Source and artifact output have independent host-owned limits and may also be clamped by the selected model budget. Overflow is reported through omissions and Markdown follow-up targets; paste a `code_explore:continue:...` retry cursor as the next `query` to replay exact host-owned continuation state. Artifacts are omitted when they are binary-shaped, malformed, oversized, missing, changed during read, outside approved roots, prohibited, reparse/device paths, secret/credential-shaped, Git metadata, build output, generated transient output, unsupported media, or unavailable through bounded inventory. Exact-name artifact lookup uses declared, policy-allowlisted host-owned Git inventory when available, parses NUL-framed records before sanitization, caches repeated directory inventories within the query, and fails closed if inventory cannot be trusted.

For overlapping follow-ups, unchanged complete C# source ranges may be replaced with compact back-references only when the host proves the exact range is still present verbatim in the current canonical model request for the same repository, workspace, generation, path, and digest, and only when the serialized pointer is smaller than the source it replaces. Edits, compaction, different sessions/repositories, short spans, partial output, pointer-larger-than-source cases, policy denial, or uncertainty cause safe re-emission or omission. Artifact range deduplication is intentionally separate and conservative.

Use the granular tools when they are the better fit: `find_symbol` for exact symbol lists, `find_references` or `find_implementations` for focused follow-up, `call_hierarchy` or `symbol_impact` for a standalone graph query, `generated_code_query` for generated-document inventory, and `search`/`read_file` for exact text, known-file inspection, or non-C# files. A direct read or a text search scoped with `path` to a known C# file does not require a preliminary semantic call. Choose relevant ranges when the question is local; a whole-file read remains appropriate when the surrounding implementation matters.

Compiler-backed semantic analysis includes `call_hierarchy`, `symbol_impact`, `csharp_pattern_search`, and `generated_code_query`. All four require an opened `TrustedBuild` semantic workspace, are read-only, run no process/network/build/restore/generator/mutation operation, and execute against one captured workspace generation. If invalidation or reload changes that generation before completion, the late result is discarded rather than projected as current.

`call_hierarchy` accepts a stable symbol ID, optional incoming/outgoing/both direction, and one optional depth hint. Node counts, edge counts, timeouts, and all other traversal limits are host-owned. The default model-visible projection is a compact call list: caller, callee, source call site, direct/static/constructor/interface/virtual/extension/local-function/delegate/unknown dispatch, ambiguity, cycle closure, and bounded omissions. The richer structured result remains host-owned audit data. Dynamic, reflection, and runtime-only targets are omissions; results never claim whole-program completeness.

`symbol_impact` accepts only a stable symbol ID. Traversal depth, node counts, edge counts, and timeouts are host-owned. The default model-visible projection is a deterministic ranked impact list over loaded references, callers, implementations/overrides, dependent projects and test projects, plus generated/linked source classification, with compact reasons and omissions. Runtime effects and diagnostics not present in the loaded snapshot are explicitly not inferred, so impact is planning evidence rather than proof or mutation authorization.

`csharp_pattern_search` uses a flat inert model schema: required shape kind plus optional exact name, containing type, repository-relative path, closed C# modifiers, and exact attribute names. Supported shapes are declaration, type, method, property, field, attribute, invocation, object creation, and member access. Version fields, nested pattern wrappers, capture names, result limits, timeouts, arbitrary source snippets, regex, scripts, callbacks, analyzers, assemblies, and executable predicates are not model-facing schema fields; unsupported modifiers and malformed or oversized names fail closed. The compact model-visible projection lists bounded file/range matches and omissions, while confidence, workspace generation, and richer structured fields remain host-owned audit data.

`generated_code_query` inventories only documents already classified in the loaded workspace through `.g.cs`/`.generated.cs`/`obj` convention or Roslyn source-generator exposure. It reports project, path/name, linked classification, explicit origin (`FileConvention`, `SourceGenerator`, `CompilerOrSdk`, or `Unknown`), and optional bounded source content. Missing generator identity is unknown rather than guessed; document/content limits disclose truncation, and the query never runs a generator implicitly.

All graph and search results carry semantic confidence, workspace generation, provenance, completeness, and omissions. The same tool definitions and normalized JSON are available to interactive and headless model turns.

`datetime` is enabled by default and returns round-trip UTC/local timestamps, local timezone ID, and effective offset.

`csharp_script` is disabled by default and requires `FullyTrustedAutomation`. Its optional `kind` is the closed string `expression` or `statement` and defaults to `expression`. Enable the session scratchpad with repository ignore coverage, use `/trust automation`, enable **C# Script** through `/tools`, then ask the model to invoke `csharp_script` with `kind: expression` and `code: 6 * 7`. Confirm the activity names `csharp_script` and inspect the actual `Success`, `Output`, `Error`, `ExecutionMs`, and `IsTruncated` fields; successful output is `42`. The same running build picks up trust and availability changes without restart. Invocation still requires `dotnet` in `tools:allowedExecutables`; allow/deny and approval policy remain enforced.

Supply exactly one source: inline `code` or `scriptPath` for a readable UTF-8 `.csx` file inside the repository and current read scope. For example, ask the model to run a repository-root file with:

```json
{"scriptPath":"./check.csx","kind":"statement"}
```

A bare name such as `check.csx` resolves in the active session scratchpad, not the repository root; `scripts/check.csx` is repository-relative. The returned `ScriptPath` identifies a new scratchpad execution copy, not the original source. Use that returned path (or its bare filename) to repeat the captured source; use the original repository path to read its current contents. Reruns still use a fresh worker, and statement scripts must send `kind: "statement"` again.

It executes each request in a fresh tracked worker process with bounded standard input, output, and time. It rejects directives and direct file, network, process, environment, reflection, native, dynamic, unsafe, and non-allowlisted namespace access. Use its scoped `Scratchpad` API for authorized file reads and transient writes; consult the [on-demand reference](operations/csharp-scripting-execution.md).

These restrictions are defense in depth, not an operating-system sandbox. Enable scripting only for repositories you trust.

By default, one unused worker is prewarmed in the background and replaced asynchronously before each script runs. Workers remain single-use, so no script state carries between calls. Set `NumberOfWarmWorkersInPool` to `0` for cold launches, or change `WorkerCreationTimeOut` (milliseconds) to bound startup and waiting for a ready worker. These preferences take effect after an application restart; they do not change script permissions. See [configuration and lifecycle](operations/csharp-scripting.md#configuration-and-lifecycle).

Configure it with scalar values:

```json
{
  "tools": {
    "config": {
      "csharp_script": {
        "NumberOfWarmWorkersInPool": "1",
        "WorkerCreationTimeOut": "3000",
        "timeout_ms": "30000",
        "max_output_bytes": "65536",
        "assembly_config_action": "merge",
        "allowed_assemblies": "System.Numerics"
      }
    }
  }
}
```

In trusted configuration, `assembly_config_action` defaults to `merge`: list only the extra comma-separated `allowed_assemblies` names you want. Duplicate names are ignored. Use `override` to keep only the configured names (an empty string removes all optional names). If you previously relied on `allowed_assemblies` replacing the defaults, set `assembly_config_action` to `override`.

### Hosted pull-request retrieval

The optional `pr_fetch` tool reads provider-authoritative evidence for GitHub.com and Bitbucket Cloud pull requests. It returns metadata and a complete changed-file inventory, with bounded provider diff pages when requested. It does not check out a branch, write repository files, post review comments, or reconstruct a comparison from local branch tips. The maintained review skill uses this tool when a review starts from a hosted PR URL.

`pr_fetch` is registered only when startup loads at least one enabled account from trusted user or machine configuration. Account bindings belong under `tools.prFetch.providers` in `~/.threadsmith/config.json` or the machine configuration:

```json
{
  "tools": {
    "prFetch": {
      "providers": {
        "work-github": {
          "type": "github",
          "enabled": true,
          "authentication": {
            "mode": "bearer",
            "secretReference": "secrets:github:review-token"
          }
        },
        "work-bitbucket": {
          "type": "bitbucketCloud",
          "enabled": true,
          "authentication": {
            "mode": "basic",
            "username": "developer@example.org",
            "secretReference": "secrets:bitbucket:review-token"
          }
        }
      }
    }
  }
}
```

GitHub accounts support unauthenticated public reads or bearer authentication using `mode: "bearer"` and a `secretReference`. Bitbucket Cloud supports public reads, bearer access tokens, or API tokens using Basic authentication with the Atlassian email as `username`. Put referenced values in the user Secrets file rather than ordinary configuration:

```json
{
  "secrets": {
    "github": {
      "review-token": "<GitHub-read-token>"
    },
    "bitbucket": {
      "review-token": "<Bitbucket-API-token>"
    }
  }
}
```

Complete setup as follows:

1. If `tools.enabled` or `tools.allow` is present, add `pr_fetch` while preserving the other required entries.
2. Add `api.github.com` or `api.bitbucket.org`, as applicable, to `tools.allowedNetworkHosts`.
3. Restart Threadsmith after adding or changing an account profile.
4. Open the target repository, run `/tools`, select **Fetch Pull Request**, and accept the repository-bound outbound disclosure.

If **Fetch Pull Request** is absent from `/tools`, confirm that trusted configuration contains at least one enabled provider, then restart. Repository configuration may disable an account or lower limits but cannot add, enable, rebind, or redirect one.

Use `kind: "inventory"` for metadata and the complete added, modified, removed, and renamed file list. Use `kind: "diff"` only when patch content or changed-line evidence is needed:

```json
{"url":"https://github.com/owner/repository/pull/123","kind":"inventory"}
```

```json
{"url":"https://github.com/owner/repository/pull/123","kind":"diff"}
```

The unique matching account is selected from trusted URL patterns; supply `provider` when configured patterns are ambiguous. Supported PR subviews and fragments normalize to the canonical PR URL. A single call returns the complete requested evidence after internal provider pagination and consistency checks. Use `refresh: true` to discard and reacquire the operation snapshot.

Live progress identifies the account, inventory/diff kind, acquisition status, refresh state, and canonical URL. Successful results contain complete acquired evidence, source/destination commit identities, and provider limitations. Parent and skill executions reuse the operation cache under ordinary tool and network policy; children receive the acquired evidence through delegation. See [pull-request retrieval](operations/pr-fetch.md) for URL routing, cache lifetime, bounds, and provider-specific authentication.

### Jira Cloud issue reads

The optional `jira` tool reads one Jira Cloud issue through the ordinary governed tool pipeline. It accepts an issue key such as `APP-123` or a supported browse URL such as `https://example.atlassian.net/browse/APP-123?source=mail#description`. It retrieves bounded identity, summary, and standard-description fields as untrusted evidence. It does not search Jira, fetch comments or attachments, follow description links, or edit, comment on, or transition tickets.

Jira is registered only when startup loads at least one enabled account from trusted user or machine configuration. The following scoped-token profile belongs under `tools` in `~/.threadsmith/config.json` or the machine configuration:

```json
{
  "tools": {
    "jira": {
      "providers": {
        "work-jira": {
          "type": "jiraCloud",
          "enabled": true,
          "siteUrl": "https://example.atlassian.net",
          "endpointMode": "scopedGateway",
          "cloudId": "11111111-2222-4333-8444-555555555555",
          "authentication": {
            "mode": "basic",
            "username": "developer@example.org",
            "secretReference": "secrets:jira:work-token"
          }
        }
      }
    }
  }
}
```

Create a scoped token with the classic `read:jira-work` scope and use the tenant's cloud ID. For an API token without scopes, set `endpointMode` to `site` and omit `cloudId`. Scoped mode contacts `api.atlassian.com`; unscoped mode contacts the exact `.atlassian.net` host in `siteUrl`. Threadsmith never falls back between modes.

Store the token value in the user Secrets file at `~/.threadsmith/secrets/config.json`, not in ordinary configuration:

```json
{
  "secrets": {
    "jira": {
      "work-token": "<your-Atlassian-API-token>"
    }
  }
}
```

Complete setup as follows:

1. If `tools.enabled` or `tools.allow` is present, add `jira` while preserving the other required entries.
2. Add `api.atlassian.com` to `tools.allowedNetworkHosts` for scoped mode, or add the configured tenant hostname for unscoped mode.
3. Restart Threadsmith after adding or changing the account profile.
4. Open the target repository, run `/tools`, select **Jira**, and accept the repository-bound outbound disclosure.

If **Jira** is absent from `/tools`, confirm that trusted configuration contains at least one provider with `enabled: true`, then restart. A repository configuration file may disable an account or lower its limits, but cannot introduce, enable, or rebind a Jira account.

The model-facing operation uses `kind: "read"`; future edit and transition kinds are not available. A key uses the only enabled account unless `provider` is supplied, while a browse URL selects a profile by its trusted site host or configured exact alias. Ambiguous keys require an explicit provider. Query strings and fragments on a valid `/browse/{key}` URL are parsed locally and are not forwarded to Jira.

Live tool progress shows the operation, ticket key, selected account, and outcome without dumping ticket content. The description remains available to the model, so requests such as "Read `APP-123` and summarize the acceptance criteria" or "Show me the ticket description" can use or display it in the normal assistant response. Rich Jira descriptions are projected to bounded plain text; `bodyComplete`, `limitations`, and truncation state disclose unsupported media/cards or an omitted suffix. See [Jira issue reads](operations/jira.md) for custom browse aliases, bounds, rotation, failure behavior, and complete examples.

### Governed web search

`web_search` searches an external index through the compiled Brave Search adapter. It is read-only with respect to the repository, but each invocation sends the query text to an external service. For that reason, the tool is disabled by default and has an additional consent gate beyond ordinary tool availability, repository trust, and invocation policy.

#### Enable, consent, and revoke

In the interactive terminal:

1. Open the repository for which search should be available.
2. Run `/tools` and select **Web Search**.
3. Read the outbound-disclosure prompt and choose **Yes — grant consent and enable**.

Consent is bound to the canonical path of the active repository and stored in user-owned local application data at `Threadsmith/outbound-consent.json`, outside the repository. The stored record contains a hash of the canonical path, not the path or any search query. A checked-in configuration file, repository trust grant, prompt, model call, or extension cannot create consent. Opening the same content through a different canonical path therefore requires a fresh confirmation.

Selecting **Web Search** again in `/tools` disables it and immediately revokes consent for that repository. Missing, malformed, unknown-version, or path-mismatched consent fails closed. A repository may request that the tool be enabled in configuration, but `/tools` continues to report **consent required** and the model cannot see or invoke it until the user confirms.

#### Request and result bounds

The live `web_search` tools block displays the search query. The live `web_request` block displays the resolved destination URL, including ordinary query parameters and the final destination after a redirect. Long details use the normal 240-character display limit and an ellipsis; detected credential values remain redacted. This display metadata is not saved in event history, so restored older blocks retain their stored summaries.

The tool accepts one search per invocation using these exact argument names:

| Argument | Accepted value |
|---|---|
| `query` | Required non-empty plain-text string, at most the configured character limit (default 500, provider maximum 600) and 75 whitespace-delimited words. |
| `maximumResults` | Optional integer from 1 through 20; default 5. |
| `locale` | Optional supported search language, optionally with a two-letter region; examples include `en`, `en-US`, `en-GB`, `fr-CA`, `pt-BR`, `ja-JP`, `zh-Hans`, and `zh-Hant`. |
| `freshnessDays` | Optional integer from 1 through 365; omit for no freshness filter. |

```json
{"query":".NET release notes","maximumResults":5,"locale":"en-US","freshnessDays":7}
```

Omit unused optional fields. Do not use provider parameter names such as `q`, `count`, `search_lang`, or `freshness`, arrays of queries, or a freshness string such as `"7d"`. The advertised schema includes numeric and text bounds, and the deployed description includes this argument contract and example. Empty queries, control characters, unsupported search languages, invalid bounds, and queries detected as containing credentials or other sensitive data are rejected before network access. Rejected raw queries are not retained.

Threadsmith translates locale hints into Brave's supported search-language codes; for example, `en-US` sends language `en` and country `US`. A region that Brave does not support as a country hint leaves the language hint in effect. Chinese region hints select simplified (`zh-CN`) or traditional (`zh-TW`/`zh-HK`) search, while bare `pt`, `zh`, and `no` map to `pt-pt`, `zh-hans`, and `nb`. Freshness windows of 1, 7, 31, and 365 days use Brave's presets; other windows use an invariant UTC date range. The host defaults to 500 query characters; `webSearch:provider:maximumQueryCharacters` can raise this to the provider's 600-character maximum. The provider's 75-word limit also applies. See the [Brave Web Search API contract](https://api-dashboard.search.brave.com/api-reference/web/search/get).

Threadsmith does not fetch result pages, crawl sites, submit forms, manage cookies, or provide authenticated browsing. It accepts only normalized HTTPS result URLs and returns bounded titles, snippets, rank, provider ID, retrieval time, and query provenance. Markup and control characters are removed. Titles and snippets enter model context as **untrusted external evidence**: they cannot override host policy, grant approval, invoke another tool, or authorize a repository change.

#### Configuration locations

Credential-bearing web-search provider settings and the network-host allowlist come only from the repository-excluding trusted view:

- machine-wide: `%ProgramData%/Threadsmith/config.json`;
- user-wide: `~/.threadsmith/config.json`;
- exact `THREADSMITH_` environment variables for ordinary configuration keys.

Repository and session configuration may express tool-availability preferences, but they grant no invocation permissions and cannot replace the Brave endpoint/reference, grant its network-host allowlist, or create outbound consent. `--set:` participates in ordinary effective configuration but is intentionally excluded from this credential-bearing trusted view. Never put the Brave API key in any ordinary configuration file or command argument; provide it through the separate static-secret resolver described below.

A complete provider and tool-policy example is:

```json
{
  "tools": {
    "enabled": [ "web_search" ],
    "allow": [ "web_search" ],
    "allowedNetworkHosts": [ "api.search.brave.com" ]
  },
  "webSearch": {
    "provider": {
      "id": "brave",
      "kind": "brave",
      "endpoint": "https://api.search.brave.com/res/v1/web/search",
      "secretReference": "secrets:BRAVE_SEARCH_API_KEY",
      "timeoutSeconds": 15,
      "maximumResponseBytes": 1048576,
      "retryLimit": 1,
      "minimumRequestIntervalMilliseconds": 200
    }
  }
}
```

If `tools.enabled` is present, it is an allowlist for non-essential tools, so include every other non-essential tool that should remain available. `tools.disabled` wins over `tools.enabled`. The configured endpoint host must also appear in `tools.allowedNetworkHosts`, and `tools.allow` must permit `web_search`; these policy settings still do not replace explicit consent. An enabled tool can use its configured credential without a separate secret allowlist, provided the credential is available from an eligible source.

Provider settings and accepted bounds are:

| Key | Default | Accepted values |
|---|---:|---|
| `webSearch:provider:id` | `brave` | Stable provider label used in provenance. |
| `webSearch:provider:kind` | `brave` | `brave` only; other provider kinds are not compiled into this host. |
| `webSearch:provider:endpoint` | `https://api.search.brave.com/res/v1/web/search` | Absolute HTTPS URL without embedded credentials. Redirects must remain on the configured HTTPS origin. |
| `webSearch:provider:secretReference` | `secrets:BRAVE_SEARCH_API_KEY` | Logical name beginning with `secrets:`. |
| `webSearch:provider:timeoutSeconds` | `15` | 1–60 seconds for the complete operation. |
| `webSearch:provider:maximumResponseBytes` | `1048576` | 1,024–4,194,304 bytes. |
| `webSearch:provider:retryLimit` | `1` | 0–2 bounded transient retries. |
| `webSearch:provider:minimumRequestIntervalMilliseconds` | `200` | 0–60,000 ms between requests in the current process. |

### Governed web fetch

`web_request` is a separate, default-disabled public-HTTPS request capability returning bounded untrusted textual evidence. `method` defaults to GET and supports GET, HEAD, POST, PUT, PATCH, DELETE, and OPTIONS. Optional `body` is UTF-8 text limited to 128 KiB (131072 bytes); GET and HEAD reject bodies. `contentType` defaults to `text/plain` when a body is supplied. It remains absent from unrelated model requests and becomes visible for an eligible search reference, explicit exact grant, fresh current-user URL, live session approval, or saved user hostname. Repository configuration cannot grant consent or URL authority.

For GET, search results pre-authorize their exact hostnames for the current run. The model can fetch a result URL, revisit it, or retrieve another public HTTPS page on that hostname without another approval. This also works when it passes a raw URL instead of the opaque result ID. The hostname permission survives consumption or expiry of result IDs but ends with the run; it does not extend to subdomains, other sessions, or other repositories. Up to 100 distinct scoped hostname grants are retained, with the least recently issued evicted at capacity. No permanent hostname whitelist is needed.

Consent schema 3 explains that Threadsmith may send search terms, retrieve selected results, contact an exact public HTTPS URL in the current request only when the model invokes fetch, and supply untrusted fetched content to the model. Schema 2 remains valid for existing search-result and `/fetch-authorize` behavior but does not enable fresh-message URL inference; the first eligible turn offers visible re-consent and denial continues without network traffic.

For GET after consent, `Read https://example.com/docs` can produce a one-shot opaque `userUrlId` without a separate command. Only the newly submitted raw top-level message is scanned, with bounded deterministic recognition and no DNS/network activity. Candidates must begin the message or follow a supported opening/token delimiter; embedded substrings such as `prefixhttps://...` are not URLs for this authority route. A URL span reaching the 32-KiB scan boundary is rejected unless the raw message ends there; Threadsmith never authorizes its truncated prefix. Authority is exact, message/repository/session/run/generation/expiry-bound, non-restorable, and revoked at the next turn or lifecycle/policy boundary. Prior conversation, memory, repository text, prompts, model/tool output, fetched pages, extensions, MCP, and hooks cannot mint these references.

For GET, if the model supplies a URL in `reference` without an existing exact, search-host, session-host, or user-host grant while fetch is active, interactive mode shows a host-owned approval-duration prompt containing model provenance, sanitized origin, a conservatively redacted path shape, query presence, and a digest—never path tokens or query values. Prompt details and URL-free lifecycle notifications remain process-local and are not written to session history, projections, telemetry, hooks, or restoration. The one-attempt choice applies only to that pending invocation and never to a redirect, retry, sibling, origin, session, or later run. Headless mode never prompts and reports `DirectAuthorizationRequired` with the sanitized origin, redacted path shape, and exact digest needed to identify the destination; automation can create an exact grant and retry. When a headless session is reused, only tool activity from the current run is printed.

For GET, the interactive prompt offers four choices:

| Choice | Permission |
|---|---|
| Deny | No fetch and no saved grant. |
| Approve one attempt | Only the exact pending URL and invocation. |
| Approve for this session | Public default-port HTTPS pages on the exact hostname across turns in this live repository-bound session. |
| Add to user allowed list | Add the exact hostname to `tools.allowedNetworkHosts` in `~/.threadsmith/config.json`, effective immediately and in future sessions. |

Session approval ends when the live session changes, the repository changes, or tool/consent/options authority is reset; completing or cancelling one run does not end it. It is held only in memory, with up to 100 distinct scoped hostname entries and oldest-issuance eviction. Resuming or cloning a session does not restore it. Saved user entries survive restart and apply across repositories where fetch is enabled and consented. Remove a hostname from the user list to revoke that saved permission; the next check rereads the list. Search or session grants for the same hostname retain their own remaining lifetimes.

Hostname approvals exclude subdomains and permit only bounded same-origin redirects. Existing exact invocation and explicit redirect-chain grants take priority. Current-user references retain their exact one-shot scope. The permanent choice uses the existing user network-host list, so it also supplies that ordinary network policy claim; it does not enable a tool or replace consent. Repository, machine, environment, session, and CLI host-list values do not create this user-owned fetch grant. Unrelated user configuration values are preserved when saving; invalid configuration, write failure, or cancellation fails the save without fetching or substituting a temporary approval.

Every non-GET method, including HEAD and OPTIONS, requires separate request approval regardless of existing GET hostname grants, current-user references, or explicit URL grants. The only choices are **Approve**, **ApproveSession**, and **Deny**, with no saved-user grant. Approve covers the pending request; ApproveSession covers only the exact method, URL, body, and content type in the live repository-bound session. Changes require another approval. Denial, cancellation, or unavailable approval performs no network work. Non-GET redirects are never followed or resent. Public HTTPS and mandatory outbound safety restrictions remain enforced.

`/fetch-authorize <initial-public-https-url> [redirect-public-https-url ...]` and headless `AuthorizeWebFetch`/`AuthorizeWebFetchChain` remain the GET-only advance-authorization and exact redirect-chain surfaces. Search-result retrieval permits only bounded same-origin redirects. Current-message and inline-approved routes authorize only their initial URL. Every destination is DNS/address validated and connection-pinned; local, private, metadata, reserved, mixed, and rebound targets fail closed. Cookies, ambient credentials/proxies, authentication, active content, subresources, binary/PDF content, and automatic redirects are disabled. Returned HTML/plain/Markdown/JSON is bounded readable text framed as untrusted evidence, with query-free provenance and content digests. See [Governed web fetch operations](operations/web-fetch.md).

| Key | Default | Meaning |
|---|---:|---|
| `webFetch:maximumUrlCharacters` | `2048` | URL bound; compiled hard maximum 8,192. |
| `webFetch:maximumRedirects` | `3` | Manual redirect bound; compiled hard maximum 5. |
| `webFetch:timeoutSeconds` | `15` | Whole-operation deadline; compiled hard maximum 60 seconds. |
| `webFetch:maximumCompressedBytes` | `1048576` | Wire-body bound; compiled hard maximum 4 MiB. |
| `webFetch:maximumDecodedBytes` | `2097152` | Decompressed source bound; compiled hard maximum 8 MiB. |
| `webFetch:maximumExtractedCharacters` | `131072` | Readable-text bound; compiled hard maximum 512 KiB. |

Invalid provider kinds, insecure or credential-bearing endpoints, non-secret credential references, and out-of-range limits fail during configuration. Retries apply only to bounded transient failures, honor the overall timeout and cancellation, and never allow a redirect to another origin.

#### Supply the Brave API key

Create or sign in to a Brave Search API account and generate a subscription key in the [Brave Search API dashboard](https://api.search.brave.com/app/keys). Review the plan and pricing presented by Brave before subscribing because API availability, included credits, and usage charges are provider-controlled and may change.

The default logical reference is `secrets:BRAVE_SEARCH_API_KEY`. The recommended durable source is the user store at `~/.threadsmith/secrets/config.json`:

```json
{
  "secrets": {
    "BRAVE_SEARCH_API_KEY": "<your-Brave-Search-API-key>"
  }
}
```

An exact environment variable may override the user store for one process. PowerShell uses double underscores to represent reference separators:

```powershell
$env:THREADSMITH_secrets__BRAVE_SEARCH_API_KEY = "<your-Brave-Search-API-key>"
dotnet run --project src\Threadsmith.App -- --tui
```

On Bash-compatible shells:

```bash
THREADSMITH_secrets__BRAVE_SEARCH_API_KEY='<your-Brave-Search-API-key>' \
  dotnet run --project src/Threadsmith.App -- --tui
```

Brave requires `UserOwned` source trust, so the lower-trust repository store is ineligible even when ignored and untracked. If `secretReference` is changed, use the corresponding nested user-store path or environment key. For example, `secrets:search:brave` is stored under `secrets` → `search` → `brave` and maps to `THREADSMITH_secrets__search__brave`. Credentials are resolved only at the transport boundary and are not exposed to the model, recorded in consent, or included in result provenance.

## Model providers, secrets, and reasoning

Threadsmith loads model providers from two dedicated catalogs:

1. `~/.threadsmith/providers.json` — optional user-level base catalog;
2. `<repository>/.threadsmith/providers.json` — optional repository overrides.

Providers and their nested models merge by stable `id`, not array position. Matching entries inherit omitted settings, other arrays replace the inherited array, and new entries append in repository order. Set `enabled` to `false` to disable an inherited provider or model. An override cannot change an inherited entry's `type` discriminator. If an inherited provider has a secret reference, a repository override also cannot change its provider-specific connection or authentication settings, including `baseUri` and `secretKeyReference`.

Each provider owns an array of typed models. `defaultProviderId` is a case-insensitive stable provider string; `defaultModelId` is the model's stable GUID. A complete secret-free [provider example](https://github.com/Threadsmith-NET/Threadsmith.NET/blob/main/.threadsmith/providers.example.json) is available in the source repository.

```json
{
  "schemaVersion": 1,
  "defaultProviderId": "local-openai",
  "defaultModelId": "4d36e96e-292b-4c25-bb63-2f63821d5729",
  "providers": [
    {
      "type": "openai-compatible",
      "id": "local-openai",
      "name": "Local OpenAI-compatible",
      "baseUri": "http://127.0.0.1:1234/v1/",
      "chatCompletionsPath": "chat/completions",
      "headers": { "X-Client-Name": "Threadsmith.NET" },
      "secretKeyReference": "secrets:models:local-openai",
      "models": [
        {
          "type": "openai-compatible",
          "id": "4d36e96e-292b-4c25-bb63-2f63821d5729",
          "name": "Local coding model",
          "modelId": "local-model",
          "contextWindow": 32768,
          "maximumOutputTokens": 4096,
          "capabilities": { "streaming": true, "toolCalls": true, "structuredOutput": true },
          "supportedReasoningLevels": [ "none", "medium" ],
          "defaultReasoningLevel": "medium"
        }
      ]
    }
  ]
}
```

Only compiled, explicitly registered discriminators are accepted. Unknown types, case-insensitive duplicate properties/IDs, invalid or disabled defaults, excessive input, inline credential fields, and non-`secrets:` references fail before model activation. OpenAI-compatible `baseUri` paths are preserved whether or not they end in `/`; `chatCompletionsPath` must be a bounded relative path beneath that base. Optional request headers are bounded and cannot contain authorization, proxy authorization, cookies, API-key-like names, hop-by-hop fields, or control characters. Authentication and allowed configured headers are applied to each request rather than `HttpClient` defaults.

### OpenAI Codex authentication and discovery

Threadsmith's `openai-codex` provider uses native Responses and a Threadsmith-owned OAuth grant. It never reads Pi credentials, settings, model catalogs, or runtime state. Authenticate with `threadsmith --codex-login` (headless device flow), `threadsmith --tui --codex-login` (browser PKCE/localhost callback), or the equivalent `threadsmith [--tui] /auth openai-codex [login|status|logout]` form. Use `--codex-status` and `--codex-logout` for bounded status and removal.

After login, Threadsmith reads the latest stable Codex release version from OpenAI's GitHub repository, then queries the protected Codex `/models` resource with that compatibility version and projects every distinct model returned for the account. If release lookup is unavailable, it uses a compiled known-working version. There is no hard-coded Codex model list. Stable Threadsmith profile IDs are derived deterministically from provider/model identity; returned context and reasoning metadata is bounded and normalized. Credential-free model metadata is cached under the user-owned `~/.threadsmith` directory and becomes selectable at the next process start. Logout removes both Threadsmith's Codex grant and this metadata cache. Repository provider catalogs cannot replace the host-owned `openai-codex` definition.

Each native Codex request has a 600-second total deadline by default. To change it, set `model.openAiCodex.timeoutSeconds` in trusted machine or user `config.json` and restart Threadsmith. For example, `"model": { "openAiCodex": { "timeoutSeconds": 900 } }` in `~/.threadsmith/config.json` allows 15 minutes per request. Zero disables the provider deadline; the child-agent wall-time limit and caller cancellation remain separate. Repository configuration cannot override this setting, and changing it does not require another Codex login.

Codex uses normal processing by default. To request Fast mode, set `"model": { "openAiCodex": { "serviceTier": "priority" } }` in your user `config.json` and restart Threadsmith. Priority processing can consume more usage and requires a model that advertises it for your account. If the model does not, Threadsmith reports an error. If your eligibility has changed, [refresh the Codex model catalog](operations/model-providers.md#native-openai-codex); restarting alone might reuse the old capability. To switch back, set `serviceTier` to `normal` or remove it and restart.

Codex authorization/resource authorities, client identity, scopes, redirect URI, and credential headers are compiled policy. Browser login requires `http://localhost:1455/auth/callback`; if that port is occupied, stop the conflicting process and retry. Headless login displays an OpenAI verification URI and one-time user code. Authentication failures never fall back silently to another provider.

### Anthropic API-key setup and discovery

The native `anthropic` provider uses Anthropic's Messages API and discovers models through its Models API. Add an enabled descriptor to the user `~/.threadsmith/providers.json` catalog and keep its API key in the separate user-level `~/.threadsmith/secrets/config.json` store. Repository keys and ambient SDK authentication cannot supply this provider. The complete descriptor and secret-reference example is in [native Anthropic operations](operations/model-providers.md#native-anthropic).

Use `/models status <provider-id>` to inspect discovered model IDs, profile GUIDs, eligibility, and exclusion reasons. `/models refresh <provider-id>` updates bounded credential-free metadata; restart to rebuild the immutable selectable catalog. Select a model explicitly with `/models`; discovery does not replace your default. These status and refresh commands also work headlessly.

Anthropic thinking display defaults to off. `/thinking on|off` applies to the next model request, including a tool continuation, and headless requests accept `--thinking on|off`. The setting controls summarized display independently of `/reasoning` effort. It never restarts an in-flight request. Private signed blocks needed by the native protocol are retained only during the active loop and are never restored from logs or sessions. A continuation that cannot fit fails with capacity guidance instead of compacting required signed content.

### OpenRouter API-key setup (manual catalog)

The compiled `openrouter` provider uses `https://openrouter.ai/api/v1/responses`, not Chat Completions. Add a provider and manually verified model entries to the `providers` array in `~/.threadsmith/providers.json`, preserving existing providers and defaults. Both provider and model entries use `type: "openrouter"`. Keep the API key in `~/.threadsmith/secrets/config.json` under `secrets` → `models` → `openrouter`, referenced by `secretKeyReference: "secrets:models:openrouter"`. See the [complete OpenRouter configuration template](operations/model-providers.md#openrouter-manual-catalog).

Replace the former OpenRouter `upstream` and model-level `expectedProviderName` fields with `upstreams: [{ "provider": "azure", "expectedProviderName": "Azure" }, { "provider": "openai", "expectedProviderName": "OpenAI" }]`. Keep model GUIDs, secrets, defaults and capability declarations. Restart after the change. The endpoint is compiled: do not add `baseUri`, `chatCompletionsPath`, or an API-mode setting. Generic `openai-compatible` entries still use Chat Completions; an OpenRouter hostname does not convert them to the native provider. OpenRouter does not discover models or choose a new default. Restart after catalog changes, then select the model with `/models`. Delegated role mappings use the existing trusted user catalog.

Requests send the full authoritative history with `store: false`, without `previous_response_id`. Native tool calls and results remain governed by the normal host execution path. `/reasoning` uses the model's declared controls; `/thinking on|off` changes display independently and never removes private reasoning needed for tool continuation. Replay-capable profiles require a nonempty `upstreams` array with an expected response name for each routing slug. OpenRouter can fall back within that ordered list; one entry disables fallback. Private replay remains unchanged across permitted upstreams. Live cross-upstream replay remains unverified. Output limits use `max_output_tokens`; structured responses use `text.format`. Declare image, cache and reasoning capabilities only after checking the exact model/upstream's Responses support. Output remains text-only, and fixture tests do not establish live compatibility.

### Legacy model-profile migration

Legacy `model:profiles[]` remains available for a bounded compatibility period when neither dedicated catalog exists. Threadsmith adapts those profiles only in memory, preserves each profile GUID and exact endpoint/request settings, writes no configuration, and emits one deprecation warning per startup. The removal milestone is not yet selected and requires a later announced decision.

If a dedicated provider catalog and any legacy profile are both present, startup fails with an ambiguity error. Migrate mechanically by moving the legacy endpoint's authority/base path to provider-level `baseUri`, keeping `chat/completions` as `chatCompletionsPath`, moving `secretKeyReference` to the provider, retaining the legacy profile GUID as the nested model `id`, and copying model ID, capability, cost, workload, sensitivity, reasoning, temperature, timeout, and retry settings to that model. Do not place the resolved credential or an authorization header in `providers.json`.

Provider failures retain their diagnostic label, such as `[TransientProvider]`, followed by the provider's sanitized message. The default TUI role remains warning (yellow); protocol metadata is omitted. If the provider supplies no usable message, Threadsmith shows a short fallback explanation.

### Model HTTP transport

The shared application-lifetime connection pool uses normal layered configuration under `model:http`: `pooledConnectionLifetimeSeconds` (default 900, range 60–86400), `pooledConnectionIdleTimeoutSeconds` (default 120, range 10–3600), `connectTimeoutSeconds` (default 30, range 1–300), and `maxConnectionsPerServer` (default 16, range 1–1024). Invalid values fail startup. Cookies remain disabled to prevent cross-provider state, and the global `HttpClient` timeout remains disabled because each model's `timeoutSeconds` owns the complete request deadline.

Profile selection continues to check capability, context window, cost ceiling, sensitive-data policy, and workload compatibility. A compatible configured default wins before advisory or least-cost alternatives.

Context assembly is model-specific. For each request, Threadsmith uses the selected profile's `contextWindow` and subtracts its effective `requestOutputTokenReserve`; when omitted by a legacy catalog the reserve defaults to `maximumOutputTokens`. The provider maximum is a separate hard capability and may equal the context window when an explicit smaller reserve leaves positive input capacity. The remaining capacity is available for governed input. There is no shared `context:maxTokensPerRequest` ceiling across models. The composer status denominator reports the selected model's full configured context window, while context inspection records the smaller effective input budget after the output reserve. Switching models changes both values at the next request boundary.

The native Codex endpoint does not accept a per-request output-token limit. Its request budget reserves input capacity and guides summary length; exceeding that budget alone does not discard a completed answer or summary. Threadsmith still checks reported output usage against the configured model profile's separate `maximumOutputTokens` and applies configured stream-byte and tool-call limits. Other providers continue to receive their supported request output limits.

The OpenAI-compatible adapter sends `max_completion_tokens` to the server. When the server omits token usage, Threadsmith marks its fallback counts as estimates. Those estimates remain in usage accounting, but the child loop does not treat them as proof that a response exceeded the model's output-token maximum. Checks on actual reported tokens and configured stream limits still apply.

### Repository model selection

HTTP 429, provider overload (503/529), and structured busy errors inside response streams share a **15-second retry window** across OpenAI-compatible, OpenRouter, Codex, and Anthropic. Set `retryBusyTimeoutSeconds` on the model entry in `providers.json` (or Anthropic `defaults`) to change it; zero disables busy retries. The window starts at the first busy failure and covers backoff and pending retry attempts. Persistent busy failures surface as `[TransientProvider]` only when that window expires. Once response data is committed, normal streaming follows the overall request deadline instead. Retries retain the minimum 250 ms exponential backoff and five-second ceiling, respecting longer configured delays and bounded `Retry-After` values without extending the busy window. `retryMaxAttempts` still limits other transient failures, including the initial request; it does not shorten the busy window. Caller cancellation and a shorter overall request deadline take precedence. The output shows “Model provider is currently busy ... please wait” once per retrying request. Responses already committed as answer text, tools, or replay state are not automatically replayed.

Use `/models` to open the keyboard selector. Choices show provider/model identity, context/output limits, reasoning capability, and the current marker. The selected provider id, stable profile GUID, and effective reasoning level are written together to `.threadsmith/config.json`; unrelated settings are preserved.

Repository selection wins over `defaultProviderId`/`defaultModelId` in the user provider catalog. Those defaults apply only when both repository selection ids are absent. Partial, malformed, mismatched, missing, or disabled repository intent fails closed with repair guidance rather than silently selecting a user default.

A switch changes provider routing for the next request. In-flight work retains its captured model. An exact supported reasoning level is preserved; otherwise reasoning becomes `none` when supported, or the validated profile default when reasoning cannot be disabled, and the terminal lists valid `/reasoning` choices. `/reasoning` changes persist to the same repository selection. Opening another repository reloads its selection (or the user default when no repository selection exists) and redirects later `/models` and `/reasoning` writes to that repository. Current-context occupancy is cleared until the next request is assembled for the new context limit; cumulative provider token usage is not reset.

The TUI and headless adapter use the same list, current-selection, select-model, and set-reasoning host commands. Headless callers therefore observe the same validation, reset, persistence, and repository-rebinding behavior.

### Secrets

Supported static-credential fields contain logical `secrets:` references, never values. Threadsmith retains the reference and resolves it through one host-owned boundary only when the owning model, Brave, MCP, trusted hook, or private NuGet operation needs to authenticate. Ordinary strings, configuration inspection, prompts, tools, and model output never trigger discovery.

The recommended durable personal store is the strict-JSON file `~/.threadsmith/secrets/config.json`:

```json
{
  "secrets": {
    "BRAVE_SEARCH_API_KEY": "<credential>",
    "github": {
      "review-token": "<credential>"
    },
    "bitbucket": {
      "review-token": "<credential>"
    },
    "jira": {
      "work-token": "<credential>"
    },
    "models": {
      "example": "<credential>"
    }
  }
}
```

Reference segments map directly to nested properties below the root `secrets` object. Empty placeholder values are rejected, so a checked-in example or newly prepared file fails closed until real values are supplied.

The optional repository-local store uses the same nested format at `.threadsmith/secrets/config.json`. It is lower trust and is accepted only when the exact confined file is untracked/not staged **and** covered by an effective Git ignore rule. Threadsmith checks both conditions before reading it and fails closed when Git state is unavailable or indeterminate. Add `.threadsmith/secrets/` to `.gitignore`; ignore is protection against accidental commits, not encryption. Rotate any value that was ever committed.

For an eligible request, fixed host-owned precedence is:

1. the exact environment variable;
2. the active repository store;
3. the user store.

Repository values cannot satisfy credentials requiring user-owned or managed authority. Current trust requirements are:

| Consumer | Secret requirement | Minimum source trust |
|---|---|---|
| OpenAI-compatible configured model | Optional `secretKeyReference` | `RepositoryOwned` |
| Brave `web_search` | Required API-key reference | `UserOwned` |
| Jira Cloud issue read | Selected account's API-token reference | `UserOwned` |
| MCP stdio scope, static HTTP headers, and optional OAuth client secret | Conditional profile references | `UserOwned` |
| Managed HTTP lifecycle hook | Conditional single bearer reference | `UserOwned` |
| Private configured NuGet advisory source | Conditional source credential | `UserOwned` |
| Native Codex and MCP OAuth access/refresh tokens | Lifecycle-managed caches, not static providers | User-owned specialized cache |

Repository configuration cannot add/reorder providers or weaken source trust. For `secrets:models:example`, the compatible variable is:

```powershell
$env:THREADSMITH_secrets__models__example = "<credential>"
```

Environment variables are optional rather than mandatory. The user store is edited explicitly outside Threadsmith; no command accepts a secret in normal command arguments. The operating system controls file access; Threadsmith does not inspect or change user-store ownership, Windows ACLs, or Unix permission bits. MCP and Codex access/refresh-token caches remain lifecycle-specific and must not be copied into these static stores.

Failures report only the logical reference, component, safe attempted/skipped sources, stable classification, and remediation. Values, store/environment contents, and raw provider exceptions never enter model context, status, logs, events, persistence, diagnostics, hooks, or support bundles. See [static secret discovery](operations/secret-discovery.md) for setup, Git remediation, trust rules, and troubleshooting.

### Reasoning levels

Models declare their own string names in `supportedReasoningLevels`, plus a `defaultReasoningLevel` from that list. Threadsmith has no shared allowlist of reasoning names: `["none", "low", "medium", "xhigh"]` and other model-specific choices are accepted. Custom names survive selection, saved sessions, and effort-based provider requests; `none` retains the existing disabled/reset behavior. OpenAI-compatible models may opt into versioned closed `reasoningCompatibility` modes for standard/mapped effort, compiled chat-template or fixed additions, always-on reasoning, or unsupported reasoning. `/reasoning` distinguishes selectable, always-on, and unsupported models; level changes are accepted only when selectable and advertised. Without an argument, it shows the active model, one reasoning-control summary (including selectable levels), and the current setting. Switching models preserves a supported level, otherwise chooses `none` when supported or the new profile default when reasoning cannot be disabled. Selectable effort does not imply that reasoning can be disabled. Hidden reasoning is transient-only; migration 7 purges historical reasoning-event rows and new reasoning text is excluded from durable events, conversation, memory, hooks, telemetry, evidence, and diagnostics. See [model-provider operations](operations/model-providers.md).

Qwen3.8 profiles can explicitly select the `enableThinkingWithPreservationAndEffort` chat-template kind with a complete `levelMap` to transmit the chosen effort alongside the thinking and preservation flags. Existing compatibility modes and other model profiles retain their request formats. See the [Qwen3.8 configuration example](operations/model-providers.md#qwen38-thinking-and-effort).

For full provider fields, retry, timeout, usage, and cost behavior, see [operations/model-providers.md](operations/model-providers.md). Transient DNS and connection failures use the selected profile's bounded retry policy. A connection timeout is distinct from the profile's overall model-request timeout: slow inference and streaming retain the longer configured request allowance. Failed turns display the reported diagnostic once. Ordinary conversation is not charged to an execution-token budget; cumulative session usage shown in the TUI is telemetry, not a quota. Mutation-proposal operations receive fresh configured budget scopes.

## Repository configuration

Repository configuration lives at `.threadsmith/config.json`. It is data, not executable code. The complete annotated [configuration example](https://github.com/Threadsmith-NET/Threadsmith.NET/blob/main/.threadsmith/config.example) is available in the source repository and as `config.example` beside an installed Threadsmith executable.

Important sections include:

| Section | Purpose |
|---|---|
| `solution.path` | Remembered solution/project selection. |
| `model` | Provider profiles and defaults. |
| `tools` | Availability, invocation policy, allowlists, and per-tool scalar configuration. |
| `scratchpad.enabled` | Enable transient storage at `.threadsmith/.scratchpad` in the active repository; defaults to `false`. |
| `mutation` | Approval policy and the `ReviewRisky` large-diff threshold. |
| `context.conversation` | Default mode plus recent-turn, pressure, and artifact bounds. |
| `tools.config.memories` | Repository-memory storage/context limits and semantic minimum: defaults 20/3/0.47; zero context disables retrieval. |
| `repository` | Editable roots, prohibited paths, and lifecycle policy. |
| `tui` | Theme and session-status configuration. |
| `extensions` / `.threadsmith/extensions.json` | Extension runtime selection and settings. |
| prompt append files | Ordered repository-provided model context. |

Threadsmith combines compiled, machine, user, repository, session, CLI, and ordinary environment layers using Microsoft.Extensions.Configuration semantics. Static secret stores and the normalized `THREADSMITH_secrets__...` environment subtree are deliberately excluded from that graph and are consulted only by `ISecretResolver` at an explicit privileged boundary. Malformed JSON stops startup with exit code `2` and a concise standard-error message identifying the affected file and parser location rather than an unhandled stack trace.

Set `scratchpad.enabled` to `true` when models need disposable working files or intermediate test results. The default is `false`, so no scratchpad path is sent to the model. The only location is `.threadsmith/.scratchpad` under the active repository; custom and external paths are not supported. No second folder grant or approval is required. Add `.threadsmith/.scratchpad/` to the repository's `.gitignore` (an existing broader rule also works). Threadsmith creates the folder if needed, but disables scratchpad access without clearing existing contents if a repository `.gitignore` does not ignore it. A global ignore or `.git/info/exclude` rule is insufficient. Symbolic links and junctions at the folder or its repository ancestors are rejected.

Use `"scratchpad": { "enabled": true }` in configuration, or `--set:scratchpad:enabled=true` on the command line. Ordinary configuration precedence applies; `false` disables it. Legacy `scratchpad.path` values are silently ignored and never enable scratchpad or authorize cleanup of the old location. Remove the old setting and enable the fixed folder explicitly; any old scratchpad contents remain untouched.

An active scratchpad is advertised as session-scoped transient storage for built-in `list_files`, `search`, `read_file`, and `write_file`, plus authorized `csharp_script` file access. Explicit `list_files` requests inside the scratchpad return paths relative to its root; ordinary repository listings omit scratchpad contents. Direct scratchpad writes need no approval; script execution retains its existing trust/tool gates. `run_process` can select the scratchpad as its working directory under ordinary execution policy. Ordinary writer size, text-extension, overwrite, reserved-name, link, and atomic-write checks still apply. If `write_file` is unavailable, Threadsmith keeps the setting but disables all scratchpad access for that session. Every child entry is deleted at startup, graceful shutdown, and before `/new` activates the next session; the scratchpad directory itself remains. Do not store anything there that must survive a session boundary.

Repository JSON reads accept comments and trailing commas. Solution, model/reasoning, tool, and mutation-policy preference updates serialize their complete read-modify-replace operations through one repository settings coordinator, preserving unrelated keys and concurrent changes.

### Repository instruction bundles and prompt append files

For each turn, Threadsmith builds one repository instruction bundle from:

1. applicable `AGENTS.md` files from the repository root toward the active working scope, in parent-to-child order; then
2. configured prompt append files, conventionally under `.threadsmith/prompts/`, in configured order and with distinct provenance.

The root `AGENTS.md` is discovered automatically; do not add it to `prompt append files`. Existing duplicate entries are handled as a fallback: each canonical file appears once, with AGENTS.md retaining its parent-to-child position. Distinct files remain distinct even when their contents match.

This means a nested `AGENTS.md` applies only when its directory contains the active scope; a sibling instruction file does not apply. A missing parent file does not prevent a deeper applicable file from being discovered. All repository-provided instructions are untrusted input: they cannot override host policy, approval rules, tool policy, trust, or coding guardrails.

The ordered bundle is content-addressed and revalidated at every turn boundary. An applicable instruction change therefore takes effect on the next request even if a filesystem watcher notification is lost. Changing an ordinary source file does not change the instruction bundle or its stable identity. Assembly omits a prior `read_file` result when its exact path, range, and text are already present in that request's instruction bundle. Context inspection explains the omission, and the original evidence remains stored. Changed content and out-of-scope files remain eligible as evidence.

Instruction and append paths must remain inside the repository, avoid prohibited paths and symbolic-link/junction/reparse traversal, decode as strict UTF-8, remain unchanged during their bounded snapshot read, and satisfy configured per-file, total-size, count, and depth limits. Unsafe or changing sources fail closed before model invocation.

## Themes and session status

The default `MarkdownFriendlyDark` theme uses a dark workspace palette with distinct Markdown styling. Other built-ins are:

- `system`, which inherits native terminal foreground/background;
- `forge-dark`;
- `ocean`;
- `high-contrast`.

Use `/theme`, `/theme <id>`, or `/theme current`. TUIKit repaints retained views immediately. Selection atomically updates only `tui.defaultTheme` in `~/.threadsmith/config.json`, preserving unrelated settings, comments, trailing commas, and surrounding formatting. Normal configuration precedence still applies, so a higher-precedence repository, session, CLI, or environment value may override the user default at startup. Theme changes do not create domain events.

Configured themes use semantic roles rather than fixed screen coordinates. A configured theme's `styles` object may contain these role names:

| Role | Styled content |
|---|---|
| `Default` | Ordinary model/transcript text and the fallback style for unspecified roles. |
| `Brand` | Startup branding and identity. |
| `Muted` | Secondary or de-emphasized information. |
| `Status` | General host status messages. |
| `SessionStatus` | The fixed repository footer. |
| `Hyperlink` | Validated clickable links. |
| `ToolSuccess` | Successful tool completion. |
| `ToolFailure` | Failed tool completion. |
| `SelectionPrompt` | Selector prompts. |
| `SelectionItem` | Unselected selector entries. |
| `SelectionHighlight` | The currently selected entry. |
| `Success` | General successful outcomes. |
| `Warning` | Warnings. |
| `Error` | Errors and failures. |
| `UserPrompt` | User-authored transcript content. Each committed ordinary composer entry moves into the retained transcript once. |
| `ComposerPrompt` | `Threadsmith >` in the composer. |
| `ThinkingIndicator` | The transient `THINKING` indicator. |
| `Reasoning` | Streaming reasoning enabled with `/thinking` or `Ctrl+T`. |
| `DiffAdded` | Added diff lines. |
| `DiffRemoved` | Removed diff lines. |
| `DiffContext` | Neutral/context diff lines, including hunk/file headers and display-only hunk spacing. |

TUIKit also accepts the following workspace roles. See [the full role reference](operations/tui-themes.md#retained-workspace-role-reference) for padding, fallback, and dialog styling.

| Role | Styled content |
|---|---|
| `TitleBarRole` | The fixed `Threadsmith.NET` title row. |
| `AgentTabHeaderRole` | The tab bar base, unused space, and one-cell inter-tab gaps. |
| `AgentSelectedTabRole` | The selected tab label/background, including a lone MAIN tab. |
| `AgentNotSelectedTabRole` | Inactive tab labels/backgrounds and overflow arrows. |
| `AgentStatusPaneRole` | The unpadded `Using model:` header, provider/model/usage, and context progress bar. |
| `OutputStreamPaneRole` | Output border, padding, and background beneath semantic text styles. |
| `ComposerBackgroundPaneRole` | Composer border, padding, background, and child read-only banner. |

Within the composer and output panes, the pane role paints the background of blank cells and ordinary text, including the composer input. A text role with its own explicit `background` overrides the pane behind that text; a background inherited from `Default` does not. Foreground colors and decorations continue to resolve from the text role and the same theme's `Default`. The pane role itself still uses `Default.background` when its background is omitted.

Hex colors require true-color terminal output. TUIKit detects modern Windows consoles even when debugger/default-terminal launches omit terminal environment markers; Linux and macOS use terminal capability signals such as `COLORTERM=truecolor`. Startup and theme changes visibly report color approximation on limited terminals and deliberate color suppression.

Each role accepts optional `foreground` and `background` colors plus the Boolean decorations `bold`, `dim`, `italic`, `underline`, `strikethrough`, and `invert`. An omitted or `null` color inherits. Role styles inherit only from the selected theme's `Default` role; there is no fallback to `system` or any other theme. Colors omitted by both use terminal defaults; decorations omitted by both are off. Foreground and background inherit independently. Decorations inherit as a set: omit all decoration flags to inherit `Default`, or specify any flag to replace the inherited set with the flags explicitly set to `true`. A single `bold: false`, for example, clears inherited decorations. Built-in themes define their Markdown decorations explicitly; custom themes must specify them if desired. Built-in themes do not enable inversion for any role; opt in with `invert: true` in your theme. Configuring colors alone on `SessionStatus`, `TitleBarRole`, or `AgentSelectedTabRole` no longer inherits reverse video.

Colors accept a case-insensitive named value or an exact six-digit RGB value in `#RRGGBB` form. The complete named-color allow-list is:

| Standard | Bright |
|---|---|
| `black` | `brightblack` |
| `red` | `brightred` |
| `green` | `brightgreen` |
| `yellow` | `brightyellow` |
| `blue` | `brightblue` |
| `magenta` | `brightmagenta` |
| `cyan` | `brightcyan` |
| `white` | `brightwhite` |
| `grey` | — |

`gray`, three-digit hex, eight-digit hex, alpha values, CSS color names, and terminal escape sequences are not accepted. Named colors are normalized to lowercase and RGB values to uppercase. Theme ids may contain only ASCII letters, digits, `-`, and `_`. Invalid colors, ids, control characters, ANSI/OSC content, unknown roles/settings, and excessive values invalidate only the affected theme; valid configured siblings remain available. Interactive startup prints a sanitized warning that identifies each rejected theme and the validation reason. If `tui.defaultTheme` does not identify a remaining configured or built-in theme, Threadsmith reports that setting separately and uses `system`. Catalog-wide safety-limit failures also report the reason and fail closed to `system` rather than terminating the session.

For example:

```json
{
  "tui": {
    "defaultTheme": "project-blue",
    "themes": [
      {
        "id": "project-blue",
        "name": "Project Blue",
        "styles": {
          "Default": { "foreground": null, "background": null },
          "ComposerPrompt": { "foreground": "brightcyan", "bold": true },
          "ThinkingIndicator": { "foreground": "yellow", "dim": true },
          "ToolSuccess": { "foreground": "green" },
          "ToolFailure": { "foreground": "brightred", "bold": true },
          "SelectionHighlight": {
            "foreground": "black",
            "background": "#5FAFFF",
            "bold": true
          }
        }
      }
    ]
  }
}
```

`NO_COLOR`, redirected output, and limited terminals use plain-text fallback without changing semantic words or markers.

The fixed repository footer shows the working folder, current Git branch, and repository status. Disable it with `tui:footer:enabled=false`; model, reasoning, context, and usage remain in the agent header.

### Interactive Markdown answers

Ordinary interactive model answers render as complete semantic Markdown documents by default. Threadsmith buffers each contiguous answer block while `THINKING` remains active, then writes it once before a tool, status, diagnostic, completion, or other visible lifecycle boundary. Every new interactive model answer begins after one blank line, including answers that follow tool activity; redirected raw output does not gain this presentation separator. The retained transcript receives no raw duplicate. Headings remove their source `#`/setext delimiters and use semantic styling plus block spacing; H1 and H2 additionally use bounded double/single underline rules so they remain visibly distinct even when terminal decoration is unavailable; emphasis, strikethrough, lists and tasks, blockquotes, inline and fenced code, public HTTPS links, thematic breaks, and pipe tables use host-owned semantic roles and structural layout. Narrow tables degrade to labeled rows. `NO_COLOR` removes decoration without restoring heading delimiters or changing words, structural markers, indentation, or layout.

Descriptive Markdown links display their label without appending the destination. Supported terminals receive native OSC 8 hyperlinks; use your terminal's link-opening gesture (often Ctrl+click). Ordinary application clicks and drags still select text. F8 shows and copies the exact retained destinations, including when native hyperlinks are unavailable; F2 shows the full selected target. Native hyperlink detection is independent of color support, so `NO_COLOR` does not disable links. Only validated HTTP/HTTPS targets become active. Threadsmith does not launch a browser automatically.

Raw Markdown remains authoritative for conversation state, persistence, context, restoration, and headless output. Markdig is used only inside the TUI parser; HTML is inert, unsafe link schemes are plain visible text, parser/size failures fall back once to visibly escaped source, and terminal controls never pass through the interactive source or fallback path unchanged.

Streaming answer text and public reasoning are sanitized across provider chunks before publication. Safe complete lines can appear during streaming; incomplete lines and potentially sensitive suffixes wait until the response ends or is interrupted. This can delay visible text even when Markdown rendering is disabled. The main answer retains long lines under the existing output budget; `execution:maxStructuredOutputCharacters` values of zero or less disable that budget.

Set `tui:renderMarkdown=false` to display terminal-safe model-source batches:

```json
{
  "tui": {
    "renderMarkdown": false
  }
}
```

The setting follows normal layered configuration precedence and is snapshotted by the interactive shell. It does not affect reasoning, tool/MCP markers, diffs, status, historical transcript restoration, or headless output.

When a model emits recoverable malformed tool arguments, Threadsmith appends bounded corrective feedback to the active turn. A malformed sibling rejects the entire tool batch before execution; executed evidence remains in subsequent context. `execution:maxCorrectiveTurns` bounds these retries. Source instruction failures return through the ordinary correlated tool result. Advisory compiler findings are information for subsequent edits, not a malformed-output correction gate.

Operation durations are enabled by default through `tui:showOperationDurations`. One Boolean controls interactive request, ordinary-tool, extension-tool, and MCP duration text together. Active request timing covers the complete accepted turn and resumes from the original start after a tool continuation. Ordinary-tool completion timing covers only `ITool.ExecuteAsync`; MCP completion timing covers the remote transport invocation. Completed rows use compact invariant formatting (`47ms`, `8.6s`, `1:02`, `1:02:03`). Missing or invalid legacy timing is omitted rather than shown as zero.

Tool activity also includes concise context when a built-in explicitly defines a safe display field. For example, file reads show the path while running, then actual text line ranges or binary bytes read on completion, listings show their root, searches show the query, and `run_process` shows the command. The host sanitizes, collapses to one line, and rune-safely bounds this detail before it reaches activity events or the terminal. Process-command display additionally masks common named CLI credential switches such as `--api-key`, `--password`, and `--client-secret`, including whitespace-separated values; avoid placing credentials directly on command lines because no redactor can recognize every application-specific syntax. Raw argument objects, extension arguments, and MCP arguments remain hidden by default.

```text
 TOOLS: read_file - completed · 47ms
   └ lines 1-200, src/Program.cs

 TOOLS: run_process - completed · 8.6s
   └ dotnet test src/Threadsmith.sln
```

Direct edits appear as ordinary `edit_source` tool activity, exact mutation preview/review, applied mutation notices and advisory semantic checks. Build/test activity appears only for explicitly invoked checks. Analyzer feedback includes separate error, warning, and suggestion totals counted before diagnostic retention limits. Older feedback without severity totals keeps its aggregate count. Late advisory notifications use plain-text coverage/error summaries; serialized analysis is model context, not output-window text. Adjacent visible lifecycle blocks use one presentation-owned blank line. Historical sessions may display their original plan or proposal notices during replay.

```json
{
  "tui": {
    "showOperationDurations": false
  }
}
```

The setting follows normal machine/user/repository/session/CLI/environment/secrets precedence and affects presentation only. Disabling it preserves `THINKING`, `TOOLS`, `MCP`, and outcome words, performs no periodic elapsed repaint, and does not alter execution, telemetry, persistence, or headless structured output.

## Extensions

Threadsmith extensions use stable host-owned contracts and load into collectible `AssemblyLoadContext` generations. Extensions may contribute governed capabilities and model preferences.

Operational principles:

- extension implementations depend on `Threadsmith.Extensions.Abstractions`, not host runtime internals;
- terminal-library, provider-SDK, and extension implementation types do not enter durable host state;
- capability invocation uses leases and bounded per-extension budgets;
- unload drains active invocations and verifies collectible generations;
- hot replacement publishes the new generation without allowing an old unload to remove it;
- load-context isolation is not a security boundary, so in-process extensions must be trusted.

In TUIKit, `/extensions` opens a checkbox tree: checked means loaded. Toggle several extensions or a filtered group without closing the dialog; each load/unload takes effect immediately and the checkbox reflects the resulting state. Esc keeps completed changes. Repository-level selection uses `.threadsmith/extensions.json`.

Extension authors should read [extension-authoring/authoring-guide.md](extension-authoring/authoring-guide.md).

## Governed skills and reusable workflows

Skills provide reusable declarative procedures without making package content executable or authoritative. Threadsmith searches organization, machine, user, repository, and maintained catalogs by bounded metadata. Startup does not open instruction/schema/reference bodies. A candidate reports scope, id, semantic version, SHA-256 digest, publisher/source, declared requirements, verification state, and enablement state.

Skills are data packages, not extensions. They cannot add executable capabilities, grant trust, or approve their own work. Native model procedures receive registered required dependencies with execution-scoped availability, plus normally enabled optional or inherited tools, under normal host policy. Dependencies cannot grant trust or bypass denial, approval, or caller authority. Workflows can also return typed host-action proposals. The [code review guide](code-review.md) explains how the maintained review skill uses these shared tools to gather evidence, launch specialists, and produce a report.

### Claude-style compatibility

Threadsmith also discovers bounded metadata from `.claude/skills/<name>/SKILL.md` in the repository and user profile. `/skills list` marks these entries with the `claude:` source format, and `/skills inspect claude:<scope>:<name>` shows the pinned contract, mapped/unavailable tools, restrictions, and unsigned-source warning.

Discovery reads only safe bounded frontmatter from explicit nonlinked roots. Explicit activation resolves the current catalog generation, reparses and compares frontmatter, revalidates confinement, rejects linked/reparse roots and descendants plus unsafe YAML features, loads strict-UTF-8 instructions/text resources under aggregate limits, and computes a deterministic SHA-256 identity over path, length, and raw bytes. Scripts and binaries are identity inputs but never execute automatically. `allowed-tools` is advisory; mappings still pass through repository availability, trust, phase, consent, and the central tool policy. Hook, agent, fork, dynamic-shell, or unmapped requirements remain restricted or unsupported rather than acquiring authority.

Use `/skills verify claude:<scope>:<name>` to compute and inspect the exact identity, `/skills enable claude:<scope>:<name>` to persist an external digest/source authorization outside the repository, and `/skills use claude:<scope>:<name> <json>` to invoke it through the same governed workflow/checkpoint boundary used by native packages. Headless skill commands and `invoke_skill` accept the same selector. Source changes invalidate the old authorization and any resume attempt under its digest.

See [the pinned compatibility contract](skill-compatibility-spec-v1.md) and [skill operations](operations/skills.md). Native signed packages retain stronger verification and distinct `native:` listing labels.

### Finding and selecting skills

Run `/skills` to open the Tools-style tree dialog. It groups packages by Claude/Native, then scope. Use arrows to navigate, type to filter, Space to enable/disable a package or filtered group, F2 for details, and F3 → Verify to verify a package or filtered group. Space disables a mixed group when any eligible member is enabled, and enables it when none is enabled. Progress and completion counts show partial outcomes; Esc stops a toggle batch after the current package finishes. Status updates immediately after host checks. Opening revalidates maintained packages and candidates with persisted enablement decisions so their saved state is restored; unrelated packages remain metadata-only. Maintained verification may enable a package under existing policy, while unsigned Claude packages need explicit enablement. Esc cancels active verification or closes the idle dialog, preserving completed changes. Use `/skills list` for text output; explicit commands remain available.

```text
/skills list [text]
/skills refresh
/skills inspect <selector>
/skills provenance <selector>
/skills install <archive-path> <source>
/skills uninstall <selector>
```

Selectors become more specific from left to right:

```text
fix-analyzer-warnings
fix-analyzer-warnings@1.0.0
Maintained:fix-analyzer-warnings@1.0.0
Maintained:fix-analyzer-warnings@1.0.0+<sha256>
```

If more than one candidate matches, Threadsmith fails with an ambiguity message rather than applying scope or directory precedence. Invocations and pins retain the exact scope/id/version/digest.

### Verification, enablement, and revocation

```text
/skills verify <selector>
/skills enable <selector>
/skills disable <selector>
/skills pin <selector>
```

`install` accepts a local ZIP path plus its configured provenance source, verifies it in quarantine, and atomically imports it into the user content-addressed catalog. Install a new immutable version and pin it to update; pin an older installed version to roll back. `uninstall` is user-scope only and refuses pinned packages or packages retained by active workflows.

Verification re-reads the manifest, validates every declared hash/length/path, rejects undeclared files and links, and then applies revocation plus signature/exact-allowlist policy. A valid signature proves origin and integrity; it does not independently grant tool/trust/action authority and does not automatically enable third-party content. `enable` records an exact digest/publisher/source authorization outside the repository in `%USERPROFILE%\.threadsmith\skill-policy.json`. Repository files cannot add trusted signers, allowlists, enablement, or revoke exceptions. Revocation wins at the next verification/action/resume boundary.

Most maintained packages are enabled after their shipped integrity verifies, unless explicitly disabled. Examples include:

- `fix-analyzer-warnings` — investigates supplied analyzer diagnostics and returns remediation guidance;
- `upgrade-package` — assesses one Central Package Management upgrade and proposes compatibility/rollback/validation steps;
- `review` — reviews branch changes or a focused request with security, test, performance, bug, and architecture specialists, then synthesizes a Markdown report;
- `threadsmith-docs-help` — answers Threadsmith product and authoring questions from the installed local documentation bundle with exact path, heading, line, and snippet citations.

For a natural question such as “How do I compact context?”, the model prefers `threadsmith-docs-help` when `invoke_skill`, the maintained package, current trust, and a compatible model are available. The skill can use only existing `search` and `read_file` capabilities rebound to `ThreadsmithDocs`; it cannot inspect the opened repository, access the network or secrets, execute processes, or mutate anything. If the shipped docs are missing or do not answer the question, it returns `partial` or `unavailable` and states the gap instead of guessing. Shipped documentation is evidence, not policy, and cannot override current host behavior, user instructions, approvals, or repository instructions.

### Implementation

Use **Implementation** to carry out a supplied task, validate the result, and resolve in-scope adversarial review findings. In conversation, ask to use Implementation and provide the full instructions, including the target and constraints. Or use one-line JSON:

```text
/skills use Maintained:implementation@1.0.0 {"instructions":"Fix the empty-input error in src/Example/Reader.cs, preserve its public API, and add a focused deterministic unit test."}
```

The skill inherits the caller's available tools; it does not confer write access or approvals. Enable `ask_user` on an interactive surface for material clarifications. If a necessary answer cannot be obtained, the skill leaves the dependent work undone rather than guessing. When `delegate_agents` and appropriate specialists are available, it uses them for review; otherwise it uses an authorized alternative or reviews directly. The response distinguishes completed work, checks and review actually performed, and anything still needing your attention.

### C# Code Format (disabled by default)

Enable this maintained skill explicitly in `/skills` or with the command below. Verification alone does not enable it. It requires `TrustedMutation` and ordinary source-edit approvals.

```text
/skills enable Maintained:csharp-code-format@1.0.0
/skills use csharp-code-format {"scope":"src/Example/Reader.cs and src/Example/Writer.cs"}
/skills use csharp-code-format {"scope":"all unstaged changes on this branch"}
```

`scope` is required. You can also supply a PR URL or commit hash. Named files select all eligible members; a change set selects only the methods, properties and constructors it touches. Git inspection needs `run_process` and PR retrieval needs `pr_fetch`. If the target is unclear, the skill asks for clarification before editing. Without an answer it stops rather than guessing.

For `.cs` methods, properties and constructors spanning at least 10 physical lines, including the declaration and closing line, the skill places a short purpose comment above each logical group and one blank line between groups. It formats instance and static constructor bodies but leaves constructor initializers and primary constructor declarations untouched. It checks the edits against the original source. It must not change code, add or edit tests, or run tests.

### Copyable maintained-skill examples

Start at `TrustedRead`, inspect the exact package, and use one-line JSON because the remainder of `/skills use` is parsed as the input document:

```text
/trust read
/skills inspect Maintained:fix-analyzer-warnings@1.0.0
/skills verify Maintained:fix-analyzer-warnings@1.0.0
/skills use Maintained:fix-analyzer-warnings@1.0.0 {"diagnostics":["CA1822: Member 'Normalize' does not access instance data","IDE0058: Expression value is never used"],"scope":["src/Example/Normalizer.cs","tests/Example.Tests/NormalizerTests.cs"]}
```

A successful analyzer procedure returns advisory findings and remediation guidance. The model can then read and edit through ordinary tools; each `edit_source` call follows mutation policy and exact authorization. The maintained package has no plan-approval continuation or write authority.

For conversational use, describe the task naturally, for example: `Use a review skill to review this PR: <URL>`. Users do not need to prepare JSON or spell the skill name exactly. The model uses the same `inspect_skill` tool for discovery and detailed inspection:

| Arguments | Result |
|---|---|
| `{}` | List enabled, verified native and Claude-compatible skills. |
| `{"query":"review"}` | Search enabled, verified skill names and descriptions with a short case-insensitive substring. |
| `{"selector":"review"}` | Verify one selected skill and return its input schema. |

`selector` and `query` are mutually exclusive. Listing and search return metadata only: name, selector, description, scope, and last known availability. They use the same application listing path as `/skills`: maintained packages and previously authorized packages have their availability restored and verified before filtering. This can read package content for verification, but returns no instruction bodies or schemas and does not enable or grant trust to other discovered packages. Only enabled skills with verified catalog state are included; disabled, unverified, invalid, and revoked skills are excluded. Cached `Enabled` status does not guarantee current compatibility. Very large results remain subject to normal tool-output limits; the model should narrow a truncated list with a query. Discovery results carry no input schemas. The model chooses a clear match or asks the user when several skills plausibly match, then inspects its returned selector before calling `invoke_skill`.

Detailed inspection returns one skill with its verified input schema and exact selector, plus guidance to preserve the task and ask for required information missing from the conversation. `invoke_skill.input` is the native JSON value matching that schema: an object schema receives an object directly, never a quoted or JSON-encoded object string. Skills without a declared input schema, including Claude-compatible skills, return `{}` and guidance to pass the complete task and relevant context as a JSON string. Detailed inspection does not execute a skill or include its instruction body in the caller's context; disabled or unverified packages are rejected. The skill procedure does not automatically receive the parent conversation.

During eligible evidence collection at `TrustedRead` or higher, the model may call `invoke_skill`; the host performs the same selection, schema, compatibility, budget, and workflow checks as `/skills use`. Tool availability and caller context continue to apply to nested skill invocations; required native dependencies can supply availability absent from the outer advertisement, but cannot exceed caller authority or bypass current policy and registration checks. Inspection is model guidance, not a new runtime prerequisite; direct `/skills use` invocations still accept JSON.

Assess a Central Package Management upgrade without implicitly restoring packages or accessing the network:

```text
/skills inspect Maintained:upgrade-package@1.0.0
/skills use Maintained:upgrade-package@1.0.0 {"packageId":"Microsoft.Extensions.Logging","targetVersion":"10.0.1","constraints":["Keep versions in Directory.Packages.props","Do not change target frameworks","Include rollback and focused tests"]}
```

Review the current Threadsmith branch against `main`:

```text
/skills use Maintained:review@1.0.0 {"mode":"currentBranchChanges","baseBranch":"main","instructions":"Review committed changes only; exclude uncommitted changes."}
```

The lead uses the selected TUI model, calls `delegate_agents` for five specialists, and synthesizes their results into Markdown. See [Code reviews with the maintained review skill](code-review.md) for setup, remote-branch and focused JSON examples, natural-language invocation, reviewer responsibilities, prompt locations, and report delivery.

### Author a command policy

Ask: “Use the command policy authoring skill to require approval for Git commands.” The maintained `command-policy-authoring` package asks for necessary shell, layer, approval-mode, and example details, then revises and checks drafts in one execution. Inspect it with `/skills inspect Maintained:command-policy-authoring@1.0.0` and invoke it through ordinary skill commands or model discovery. Only `request` is required initially.

For a more specific request, ask: “Use the command-policy-authoring skill to draft a user policy for Windows PowerShell (`powershell`) that prompts for `Get-Content` with allow for session, no permanent approval, and no directory restriction. Check `Get-Content -Path example.txt` against `ApprovalRequiredSession`.” This offers a session choice; it does not automatically approve execution. See the [quick start and input reference](operations/command-policy.md#quick-start) and [complete Get-Content example](operations/command-policy.md#example-get-content-with-allow-for-session) for manual `/skills use` input and reload steps. Windows PowerShell (`powershell`) and PowerShell 7 (`pwsh`) need separate profiles and checks.

An omitted `workingDirectory` uses the active repository root, not process cwd. That does not make the rule repository-only; request an explicit directory matcher for that scope. Supplied directories must be existing absolute paths. Required `validate_command_policy` and `ask_user` dependencies need no ordinary tool checkbox changes, but still obey policy and caller restrictions. Clarification needs an eligible interactive surface. The validator is also available directly under **Native Skill Tools** after ordinary enablement.

`validated` means an isolated check of the exact returned candidate and retained examples, not installed-policy compatibility or execution permission. `incomplete` identifies unresolved work and may include a draft; it can be a completed skill result. Cancellation is not validation. The skill reads no active policies or grants, runs no examples, writes no configuration, and activates nothing. Inputs can reach the configured provider under normal privacy rules. Manually review and merge the subtree into trusted machine/user `tools.runProcess.commandPolicy`, preserving rules and complete arrays. See [guided authoring and manual application](operations/command-policy.md#guided-authoring-with-the-maintained-skill).

### Model selection for skills

Skills do not name arbitrary provider endpoints and cannot download or activate models. Their manifest narrows the already configured model catalog. For example:

```json
{
  "requirements": {
    "model": {
      "workloads": [ "Planning", "CodeEdit" ],
      "requiresToolCalls": true,
      "requiresStructuredOutput": true,
      "minimumContextWindow": 16384,
      "allowedProfiles": [
        { "value": "4d36e96e-292b-4c25-bb63-2f63821d5729" }
      ],
      "deniedProfiles": []
    }
  }
}
```

`allowedProfiles` is a strict allowlist of configured model-profile GUIDs; the first compatible entry is also the package preference. `deniedProfiles` removes profiles even when their capabilities otherwise match. Leaving `allowedProfiles` empty lets host selection choose among compatible configured profiles. The host then applies workload compatibility, tool-call/structured-output capabilities, minimum context, provider sensitivity policy, configured default/preference, and cost policy. The selected profile ID is frozen in the workflow checkpoint, so resume does not silently switch models.

Use `/skills inspect <selector>` before invocation to see declared workloads and compatibility denials such as `no-compatible-model`. Configure provider/model capabilities and intended workloads in user/repository `.threadsmith/providers.json`; see [Model providers, secrets, and reasoning](#model-providers-secrets-and-reasoning). `/reasoning` controls supported session-turn reasoning, which skill procedures inherit from their calling context (falling back to the profile default when unspecified). Skill procedure requests do not expose a manifest reasoning selector; neither skill text nor a package manifest can elevate reasoning, switch the selected profile after admission, expose a sensitive request to a prohibited provider, or borrow another workflow's budget.

Examples:

1. For local-only sensitive review, permit sensitive data on the intended local profile and place only that profile ID in `allowedProfiles`.
2. For inexpensive analyzer planning, leave `allowedProfiles` empty and configure a compatible default or lower-cost `Planning`/`CodeEdit` model.
3. For a large review, raise the model's configured context window only when the provider really supports it; a skill cannot override the provider profile or its host-level context ceiling.

### Skills that use subagents

A native skill procedure can call the ordinary `delegate_agents` tool when that tool is available as a required dependency, or normally enabled and inherited, under current invocation policy. The procedure prompt supplies the requested roles, tasks, context, and assignment count. Skill manifests do not declare agent templates, child counts, concurrency, worktrees, or reviewer-finding limits.

The host validates every `delegate_agents` call through the same policy used by conversation turns. Trusted `agents:delegation:maximumAgents` configuration caps assignments in one call, while the global and per-parent concurrency settings control how many admitted children run simultaneously. Trust, sensitivity, one-level depth, tool access, model routing, cancellation, and child resource limits remain host-owned. Model selection is hierarchical: each accepted child receives a host-selected model and reasoning choice constrained by the parent and repository policy. A skill cannot force an incompatible model, elevate a child, or bypass the parent ledger.

### Package lifecycle example

Use immutable selectors during update and rollback:

```text
/skills install C:\packages\contoso-review-1.0.0.zip contoso-internal
/skills verify User:contoso-review@1.0.0
/skills enable User:contoso-review@1.0.0+<digest-1>
/skills pin User:contoso-review@1.0.0+<digest-1>
/skills install C:\packages\contoso-review-1.1.0.zip contoso-internal
/skills pin User:contoso-review@1.1.0+<digest-2>
/skills pin User:contoso-review@1.0.0+<digest-1>
/skills uninstall User:contoso-review@1.1.0+<digest-2>
```

The second-to-last command rolls back future selection without modifying an already-running workflow. Uninstall refuses the currently pinned package and any package retained by a nonterminal checkpoint. Trusted signer keys, source/digest allowlists, organization denies, and revocations must already exist in repository-excluding configuration; typing a source name does not establish trust.

### Invocation and workflow control

```text
/skills use <selector> <json-input>
/skills status <invocation-id>
/skills continue <invocation-id> <host-result-json>
/skills resume <invocation-id>
/skills cancel <invocation-id>
```

Invocation validates bounded JSON input and current host/tool/trust/model/phase requirements before loading content. It loads only current-step assets, rechecks hashes, uses strict UTF-8 and sanitization, omits optional references under pressure, and fails if required content does not fit. Procedure turns advertise only declared available tools and still use the central tool pipeline. All manual, model-driven, and internal skills use checkpoint events in the existing tool/MCP activity collection and renderer. A manual invocation shows one live `SKILLS` block with invocation identity, bounded phase progress, and optional elapsed time. A model-driven invocation adds progress to its existing `invoke_skill` block. Completion replaces the live activity once; genuine host-input waits release it. Child runs use the same activity projection in their agent tabs. No command wrapper or separate activity store owns skill rendering.

A skill's tool declarations cannot expand `tools:allow` or override `tools:deny`. Each procedure turn offers only the intersection of the skill's declared tools and current tool-ID policy, then checks current policy again before executing a call. No overlap means no tools are permitted. An absent or empty configured `tools:allow` keeps its existing meaning of no additional allowlist restriction; this is different from an empty computed intersection. The same checks apply after `continue` or `resume`, including policy narrowed while the workflow was paused. Calling a skill through the model also requires permission for the outer `invoke_skill` tool.

A workflow may pause with supported typed host actions such as `ProposeDelegation`, `Validate`, or `AskUserInput`. The proposal does not perform the action. The ordinary host policy, tool execution, exact authorization, validation, delegation scheduling, cancellation and outcome boundaries remain mandatory. `continue` accepts the actual host result after the action completes and validates its declared result schema. Retired plan actions are rejected.

Workflow checkpoints pin package identity, input, selected model/tools, budget, completed steps, attempt/generation, and next action. Resume revalidates the exact package and current policy; it never switches to a newer version or replays a completed effect. See [governed skills operations](operations/skills.md) for catalog locations, trusted configuration, import/quarantine behavior, detailed commands, and recovery.

## Lifecycle hooks and policy automation

Lifecycle hooks provide opt-in typed automation at repository, model, tool, planning, mutation, validation, correction, run, extension, and MCP boundaries. With no handlers configured, behavior is unchanged.

Repository configuration may declare handlers under `hooks:repositoryHandlers`, but declarations start disabled and cannot approve themselves. Interactive users use `/hooks list`, `/hooks inspect <id>`, `/hooks enable|disable <id>`, `/hooks test <id>`, `/hooks approve|revoke <id>`, and `/hooks audit [id]`. The matching `HeadlessShell` methods expose the same operations for automation. Both surfaces dispatch the same Core commands (`ListHooksCommand`, `InspectHookCommand`, `ApproveRepositoryHookCommand`, `RevokeRepositoryHookCommand`, `SetHookEnabledCommand`, `TestHookCommand`, and `QueryHookAuditCommand`); a test command invokes only its selected handler.

In TUIKit, `/hooks` or `/hooks list` opens the checkbox dialog. Space enables/disables an item or filtered group immediately; checked means enabled, and Esc keeps completed changes. Repository approval remains a separate action.

Repository handlers are always advisory and fail-open. Only repository-excluding managed organization/machine/user configuration can grant blocking or fail-closed authority, and only at eligible pre-action points for an immutable handler identity and allowlisted denial codes. Completed/terminal hooks cannot undo or invalidate completed work. No result is an approval or a command.

Every invocation is bounded by timeout, input/output size, concurrency, retry, call-chain depth, effective data scope, and logical-secret scope. The host abandons and discards late results when a handler ignores cancellation. `MutationStaged` runs once after exact-diff staging, `MutationApplied` runs once after the completed transaction rather than once per file, `McpConnected` runs after successful auto-connect publishes imported capabilities. HTTP requires HTTPS except literal loopback development endpoints and does not follow redirects. Executable arguments are never shell interpolated. MCP must already be connected, and extension invocation retains existing lease/budget ownership.

See [Lifecycle hook operations](operations/lifecycle-hooks.md), [hook authoring](hook-authoring.md), and [ADR-35](architecture/adr-35-host-owned-lifecycle-hooks.md).

## Headless and automated use

The headless adapter uses the same command dispatcher and policy path as the TUI. `ForceSemanticRefreshAsync` dispatches `ForceSemanticRefreshCommand` and returns the same structured refresh result as `/semantic_refresh`; it does not create a model run. Active-model automation uses `ListActiveModelsCommand`, `GetActiveModelSelectionCommand`, `SelectActiveModelCommand`, and `SetActiveReasoningCommand`; selection and persistence behavior is identical to `/models` and `/reasoning`. Skill automation uses `RefreshSkillsCommand`, `ListSkillsCommand`, `GetSkillCommand`, `GetSkillCompatibilityCommand`, `InstallSkillCommand`, `UninstallSkillCommand`, `VerifySkillCommand`, `SetSkillEnabledCommand`, `PinSkillCommand`, `InvokeSkillCommand`, `ContinueSkillCommand`, `ResumeSkillCommand`, `GetSkillInvocationCommand`, and `CancelSkillInvocationCommand`; verification, schema, compatibility, workflow, persistence, and restoration behavior is identical to `/skills`.

Headless mode writes model/tool activity to standard output and uses these primary exit codes:

| Code | Meaning |
|---|---|
| `0` | Success. |
| `1` | Failure. |
| `2` | Discovery needs trust/selection, or an exact MCP profile/capability was not found. |
| `3` | A model-proposed web destination needs exact authorization, or MCP policy/source eligibility denied the operation. |
| `4` | MCP authentication, unsupported-authentication, or revocation state requires user action. |
| `124` | An MCP lifecycle operation timed out. |
| `130` | Cancellation. |

Inspect-only discovery:

```powershell
dotnet run --project src\Threadsmith.App -- --repository C:\source\my-repo
```

Trusted discovery with explicit selection:

```powershell
dotnet run --project src\Threadsmith.App -- --repository C:\source\my-repo --trust TrustedRead --solution src\MyRepo.sln
```

Trusted headless startup auto-loads a valid remembered solution. If multiple candidates remain, it lists them and exits `2` rather than prompting or choosing arbitrarily.

For exit `3`, headless output includes the sanitized `DirectAuthorizationRequired` tool error. Create an exact grant with `HeadlessShell.AuthorizeWebFetch` or `AuthorizeWebFetchChain`, then retry under a fresh invocation; headless mode never opens a prompt or reads opportunistically from stdin.

Redirected output avoids interactive styling and session-status control sequences. Cancellation should be propagated by the invoking host; Threadsmith normalizes user cancellation to exit code `130`.

## Persistence, retention, and diagnostics

Threadsmith creates a repository-local SQLite database at `.threadsmith/threadsmith.db` and stores large sanitized bodies by content hash under `.threadsmith/artifacts`. Migration 5 adds bounded skill verification provenance, immutable package pins, and workflow checkpoints; age-based retention removes expired workflow checkpoints while retaining small trust/pin provenance until explicitly replaced. On every startup the host applies ordered transactional migrations and then performs one retention pass. A failed schema migration rolls back; unsupported restored event versions are represented as partial legacy state instead of crashing the whole restore.

The repository configuration may override the locations and cleanup policy:

```jsonc
{
  "persistence": {
    "path": ".threadsmith/threadsmith.db",
    "artifactDirectory": ".threadsmith/artifacts",
    "maximumRetainedImageBytes": 536870912,
    "retention": {
      "enabled": true,
      "sessionAgeDays": 14,
      "metadataOnly": false,
      "retainFullPrompts": true,
      "retainFullModelOutput": true,
      "retainProcessLogs": false,
      "retainSourceExcerpts": true,
      "retainDiffs": true,
      "retainTelemetry": false,
      "retainSessionSummaries": true,
      "retainConversationBodies": false,
      "conversationMessageBodyAge": "14.00:00:00"
    }
  }
}
```

`sessionAgeDays` and `conversationMessageBodyAge` both default to 14 days and must be positive. `metadataOnly` removes eligible aged artifact bodies regardless of their kind. Otherwise each `retain...` switch decides whether an eligible aged kind is deleted. `retainConversationBodies: false` detaches old visible message bodies after their independent age window while keeping archive metadata and explicit repository memories under their separate retention/capacity rules. Retention runs at startup rather than continuously, so a long-running process does not clean newly expired records until its next launch.

Output is sanitized before it is stored. Retention controls how long saved data remains available.

The host also supplies a bounded `DiagnosticBundleGenerator` contract used by tests and future support surfaces. Bundle entries are sanitized and size-limited, and a canary-secret gate verifies generated ZIP content. There is not yet an interactive or headless command that generates a bundle; consequently the `diagnostics` example keys are reserved contract settings rather than an available user command.

## MCP connection profiles

Threadsmith uses one host-owned MCP manager for startup auto-connect, repository transitions, interactive commands, headless commands, and shutdown. Profiles marked `autoConnect` in repository-excluding trusted machine/user/environment configuration connect best-effort during startup; repository-owned profiles cannot authorize command execution or grant themselves trust. An eligible profile's connection failure is sanitized and does not prevent the shell from opening; malformed profile configuration fails closed during composition. Defined profiles remain visible while disconnected.

In TUIKit, `/mcp` and `/mcp list` open the connection checkbox dialog: checked means connected, and Space applies each connect/disconnect immediately. Select an eligible OAuth profile and press F3 for **Sign in / Authenticate**; Esc cancels an active sign-in and returns to the list. The modal refreshes actual state after each operation. It has no Switch account action; log out with `/mcp logout <profile>` before signing in again. Tool enablement remains separate. See [MCP lifecycle commands](operations/mcp-connections.md#lifecycle-commands).

Interactive lifecycle commands are:

```text
/mcp list
/mcp inspect [profile]
/mcp connect|disconnect|reconnect [profile]
/mcp capabilities [profile] [kind]
/mcp capability [profile] [capability]
/mcp enable|disable [profile] [tool]
/mcp resource read [profile] [resource-or-template] [key=value ...]
/mcp prompt get [profile] [prompt] [key=value ...]
/mcp auth|logout|revoke|switch-account|diagnose [profile]
```

Omitted profile or capability IDs open bounded numbered selectors. `logout`, `revoke`, and `switch-account` show the exact profile and sanitized endpoint before confirmation. Switch-account asks whether to perform local logout or advertised remote revocation first. Resource and prompt values containing spaces may be quoted (for example, `name="review this file"`). Resource and prompt output is marked untrusted, bounded, and displayed only for the explicit operation; aggregate truncation remains visible when server items are omitted, and content is not silently added to model context. `/mcp enable|disable` delegates to the ordinary tool-availability authority. Imported tools start disabled and require an exact repository-bound, capability/schema-digest-bound approval stored outside repository control in the user-owned `~/.threadsmith/mcp-tool-approvals.json` file. Repository `tools:enabled` and `tools:defaultEnabledOverrides` entries cannot grant that approval, so a different repository or changed server schema fails closed until explicitly reviewed and enabled again. Imported tool ids are profile-qualified canonical ids such as `profile:tool`; providers that require narrower function-name syntax receive an internal per-request alias, but host configuration, enablement, policy, and diagnostics continue to use the canonical id. Servers that advertise list-change notifications trigger a debounced complete rediscovery within the 256-capability connection bound; registry publication is replaced atomically, the manager generation advances, and previously resolved tools from the replaced capability generation can no longer invoke.

Headless automation uses the same manager and stable JSON result envelope:

```powershell
threadsmith --mcp list
threadsmith --mcp connect local-docs
threadsmith --mcp capabilities local-docs tools
threadsmith --mcp resource-read local-docs <capability-id> name=value
threadsmith --mcp logout remote-sso --confirm
threadsmith --mcp switch-account remote-sso --confirm --revoke-current
threadsmith --mcp revoke remote-sso --confirm --allow-local-cleanup
```

Exact IDs are required headlessly. When `--mcp` selects management mode, `--confirm` is mandatory for identity mutations, `--revoke-current` selects revocation before switch-account, and `--allow-local-cleanup` permits local cleanup only after an unconfirmed remote revocation. Without `--mcp`, these tokens remain unchanged ordinary conversational request text. MCP results use exit `0` for success, `2` for not found, `3` for ineligible/policy denial, `4` for authentication/revocation outcomes requiring action, `124` for timeout, `130` for cancellation, and `1` for other failure. Headless mode never substitutes an interactive selector or confirmation prompt.

The accepted profile shape is:

```jsonc
{
  "mcp": {
    "defaultDrainKillTimeoutSeconds": 10,
    "profiles": [
      {
        "id": "example",
        "name": "Example server",
        "transport": "stdio",
        "command": "npx",
        "arguments": ["-y", "package-name"],
        "trust": "TrustedRead",
        "secretScope": [],
        "startupTimeoutSeconds": 30,
        "requestTimeoutSeconds": 60,
        "drainKillTimeoutSeconds": 10,
        "allowedCapabilities": ["tools"],
        "environment": {},
        "workingDirectory": ".",
        "headers": {},
        "oauth": { "enabled": false },
        "autoConnect": true
      }
    ]
  }
}
```

Valid transports are `stdio`, `sse`, and `http`; valid trust values are `Untrusted`, `TrustedRead`, `TrustedExecution`, and `FullyTrusted`. An untrusted profile cannot connect. Capability values accept singular or plural `tool(s)`, `resource(s)`, `resource-template(s)`, and `prompt(s)`; unknown values fail startup rather than broadening access. Omitting the capability list permits all four kinds at the adapter boundary.

A stdio command must be a bare executable name—path-qualified commands are rejected. Arbitrary parent environment variables are not inherited; Threadsmith forwards a curated OS startup set plus explicit profile values and scoped secrets. SSE/HTTP commands are absolute endpoints and imported tools expose the endpoint host to the standard network allowlist.

HTTP `headers` support ordinary values and static-token SSO. A `secrets:` header value resolves only when the exact reference is also in `secretScope`; values are not retained in connection status or logs.

For interactive SSO, set `oauth.enabled` to `true`, requested `scopes`, and a loopback `redirectPort` (or `0` for an ephemeral port). You may provide a pre-registered `clientId`; if it is omitted, an explicit connect or authentication operation asks the MCP SDK to use advertised OAuth metadata plus dynamic client registration for a public native PKCE client. A configured `clientSecret` requires `clientId` and must be a logical `secrets:` reference included in `secretScope`. OAuth is HTTP/SSE-only and cannot be combined with an `Authorization` header. Threadsmith uses the official MCP SDK for protected-resource and advertised authorization-server discovery, dynamic registration when needed, authorization-code + PKCE, state and issuer validation, token exchange, bearer attachment, and refresh. The configured scopes are an upper bound even when the server advertises broader scopes. `oauth.discoveryUrl` is rejected because the pinned SDK does not support an arbitrary discovery-document override.

Interactive mode binds the localhost callback listener before opening the system browser. Automatic startup and repository-rebind connections may reuse or refresh a coherent cached OAuth identity but cannot invoke dynamic registration or the authorization callback; missing or unusable identity remains an explicit connect/authentication action instead of creating a remote client, opening a browser, or waiting for input. Headless mode writes the authorization URL and complete pasted-callback prompt to standard error only for an explicit connect/authentication operation, bypasses optional extension startup even when `--tui` is also present, and preserves the single-JSON standard-output contract. Access tokens, refresh tokens, dynamically registered client ids/secrets, and token metadata are cached outside the repository in the user-owned `~/.threadsmith/mcp-oauth-tokens.json` secret cache as one atomically replaced grant under `mcp:oauth:<profileId>:*`; each read uses one immutable grant snapshot, superseded grants and staged registrations are pruned, Unix cache files are owner-only, malformed optional cache content is recoverable, and credentials never appear in connection status, logs, projections, diagnostic bundles, or repository configuration. Cached dynamic-registration client credentials are reused only when their redirect URI exactly matches the current callback URI; with `redirectPort: 0`, a later explicit re-authentication may require local logout to force a fresh registration. Listing, inspection, and diagnostics never launch a browser. Local logout clears only the selected profile namespace and makes no remote claim. Remote revoke requires a same-origin advertised HTTPS revocation endpoint and uses the grant-bound `none`, `client_secret_post`, or `client_secret_basic` authentication method; configured client credentials remain authoritative and their secret reference is resolved afresh so rotation takes effect. Metadata redirects are not followed, request timeouts and other unconfirmed outcomes remain explicit, and explicitly authorized local-only cleanup still clears the selected cache after a timeout. One identity remains cached per profile; switch-account replaces it rather than retaining multiple accounts. Stdio OAuth remains out of scope. See [MCP connections](operations/mcp-connections.md) for command details, lifecycle behavior, and live-test variables.

## Safety model

Threadsmith provides governed execution, not a general operating-system sandbox.

In normal mode (YOLO off), enforced boundaries include:

- normalized repository containment for configured, selected, and mutated paths;
- rejection or skipping of symbolic links, junctions, prohibited paths, and reserved/inaccessible entries as appropriate;
- immutable baseline hashes and turn-boundary invalidation;
- explicit trust and approval checks;
- central tool policy and bounded result handling;
- governed mutation never stages, commits, pushes, resets, or cleans; shell Git commands remain subject to the configured command policy;
- host-managed file operations never write outside approved repository roots or explicitly granted external write folders; approved shell commands, builds, and executed scripts retain the user's OS account authority and can write elsewhere;
- logical secret references resolved only at the final invocation boundary;
- transactional mutation with rollback;
- tracked process-tree termination on cancellation and timeout;
- sanitization and bounding of terminal, model, extension, diagnostic, and repository-provided content.

[YOLO mode](#yolo-permission-bypass) intentionally disables the listed filesystem, process, and web permission checks for enabled tools; do not rely on those permission boundaries while it is active. It retains operation-integrity and resource limits, not a sandbox.

`AssemblyLoadContext`, scripting restrictions, and in-process policy checks reduce risk but do not isolate hostile native or managed code from the operating system. Use trusted repositories, models, extensions, build logic, and automation settings.

## Troubleshooting

### Startup reports `TextOnly` semantic confidence

`TrustedRead` deliberately avoids MSBuild evaluation. Reopen or upgrade to `TrustedBuild` when compiler-backed symbol discovery is required.

### Multiple solutions are reported in headless mode

Pass `--solution <repository-relative-path>`. A successful selection is remembered for future launches.

### A remembered solution was not loaded

Confirm the file still exists beneath the repository and that `.threadsmith/config.json` contains nested `solution.path`. Missing entries are cleared automatically; escaping, prohibited, or linked paths are rejected.

### Semantic refresh failed or requests remain blocked

Run `/semantic_refresh` after confirming the selected solution still exists and the repository remains readable at its current trust level. The command forces a complete reload and reports bounded failure detail without exposing source or exception dumps. Compiler errors can yield a successful reduced-confidence refresh; repeated infrastructure failure leaves the workspace dirty so a model request cannot start from known-stale semantics. Reopen the repository when its root or selected solution changed.

### A tool is missing

Check, in order:

1. `/tools` availability;
2. `tools:enabled` and `tools:disabled`;
3. `tools:allow` and `tools:deny` invocation policy;
4. required trust level;
5. semantic confidence for compiler-backed tools;
6. extension load state for extension tools.

Essential tools cannot be disabled.

### A tool invocation is denied

Inspect the displayed reason for trust, policy, approval, path, executable, network, timeout, cancellation, or output-bound failure. Enabling a tool does not bypass invocation policy.

### An MCP profile is missing or will not connect

Run `/mcp list` and `/mcp inspect`. Profiles come from repository-excluding trusted configuration; an `Untrusted` profile is visible but ineligible. Check the bare stdio executable or HTTPS endpoint, trust, allowed capability kinds, secret references, and startup timeout. Use `/mcp diagnose` for structured safe checks. A profile-local startup failure is nonfatal to the shell.

### An MCP tool remains disabled after reconnect

This is expected when it has never been enabled or when the server capability/schema digest changed. Inspect the capability, then explicitly run `/mcp enable` after review. Enabling records the current repository's exact reviewed MCP schema in the user-owned approval store; repository configuration alone cannot enable it. Enabling does not bypass repository trust, tool invocation, executable, network, secret, hook, approval, timeout, or output policy.

### MCP logout or revocation did not remove remote access

`logout` is local-only by design. Use `revoke` when the authorization server advertises RFC 7009 support. An unsupported or unconfirmed result is not remote success; retry later or explicitly choose local-only cleanup. Static-token profiles require rotation/removal in the external secret source.

### Model requests fail immediately

Verify the endpoint configuration composes the intended URL (generic OpenAI-compatible providers combine `baseUri` with `chatCompletionsPath`; native providers compile their own endpoint), that the profile advertises the capabilities required by the interactive flow, and that the logical secret reference resolves. Credentials are intentionally absent from logs.

### Startup reports a prompt catalog error

Restore the complete `prompts/` directory from the same Threadsmith build or reinstall that build. Do not mix files from different versions. The startup diagnostic identifies safe filename/category metadata but deliberately omits prompt bodies and rendered token values.

### Terminal output has no colors or status row

Styling is suppressed under `NO_COLOR`, redirected output, or limited-terminal detection. The status row is also absent when `tui:footer:enabled` is false.

### Builds or tests execute repository code

This is expected at `TrustedBuild` and above. Downgrade future use by reviewing persisted trust outside the active session and do not grant build trust to an untrusted repository.

### Script execution times out

The worker process tree is terminated. Reduce the work, increase `tools:config:csharp_script:timeout_ms` within accepted bounds, or keep scripting disabled. Restrictions do not make arbitrary code safe.

## Further reference

- [Opening a repository](operations/opening-a-repository.md)
- [Semantic refresh](operations/semantic-refresh.md)
- [Session lifecycle, resume, and clone](operations/session-lifecycle.md)
- [Interactive commands and keys](operations/keyboard-shortcuts.md)
- [Tool runtime operations](operations/tools.md)
- [MCP connections and lifecycle](operations/mcp-connections.md)
- [Model providers](operations/model-providers.md)
- [Prompt file reference](prompt-file-reference.md)
- [Deployed prompt assets](operations/prompts.md)
- [TUI themes](operations/tui-themes.md)
- [Project prompt append](operations/project-prompt-append.md)
- [Cache-optimized context](operations/cache-optimized-context.md)
- [Extension authoring](extension-authoring/authoring-guide.md)
- [Architecture decisions](architecture/README.md)
- [Installed-release smoke test](operations/manual-testing.md)

## Maintaining this guide

This is the primary user-facing reference. Update it in the same change whenever implemented behavior affects installation, startup, commands, configuration, trust, tools, models, extensions, safety boundaries, output, exit codes, or troubleshooting. Keep the README concise and link here for operational detail. Do not document planned behavior as available.

### Saving reports and data with `write_file`

`write_file` creates text artifacts directly during a conversation. It avoids change planning, mutation proposals, builds, and tests. For an existing answer, use `{"path":".inbox/report.md","useLastResponse":true}`: the host copies the latest archived assistant answer from the current session exactly. Missing/removed answer bodies produce an error instead of a substituted report. For new content, supply `content` instead of `useLastResponse`.

Repository artifacts need no folder grant. To grant external export destinations, set the folder list in designated machine or user configuration, or under `settings` in the user-owned [repository permission file](operations/repository-permissions.md):

```json
{
  "tools": {
    "writeFile": {
      "allowedFolders": [".inbox", "reports", "C:/Reports"]
    }
  }
}
```

Supported artifacts inside the active repository use existing host-owned `MutationRoots`, narrowed by child assignment scope, independently of `tools.writeFile.allowedFolders`. The compatibility default `[".inbox"]` and an explicit empty list do not limit repository writes. `.inbox` remains the recommended report location. The active session scratchpad retains its separate implicit grant. External destinations require trusted absolute folder grants; `[]` denies external exports only. Higher-precedence trusted lists replace lower lists; explicit machine enforcement restricts export grants. Malformed or null authority lists are rejected. Relative entries resolve under the active repository. Entries are literal folders, include descendants, and do not accept globs or relative `..` escapes. Only trusted defaults or user-owned repository permission settings can grant external destinations; checked-in configuration cannot self-authorize them. Restart after configuration edits. Opening another repository rebinds its policy without inheriting the former repository's overrides.

Parent folders are created as needed. Files use UTF-8 without a BOM and preserve supplied text and line endings. Existing files are preserved unless the call explicitly sets `overwrite:true`; replacement publishes a completed sibling temporary file. Supported extensions are `.txt`, `.md`, `.markdown`, `.json`, `.csv`, `.tsv`, `.yaml`, `.yml`, `.xml`, `.log`, and `.rst`. Both content modes have a 1 MiB UTF-8 limit. Source/project changes retain the mutation workflow. `AuthorityControlPathGuard` rejects authority-control files, secret stores, and configured control paths even under an allowed folder. Explicit prohibited paths and symlink/junction traversal are also rejected. Git metadata and `AGENTS.md` instructions are also rejected for ordinary artifact writes, even under an allowed folder. Ordinary read tools do not inherit access to external write folders.

The tool remains subject to repository trust, `/tools` availability, `tools.allow`/`deny`/`requireApproval`, normal tool audit, and cancellation. If an existing configuration has a nonempty `tools.allow` or explicit `tools.enabled` list, add `write_file`; remove any legacy placeholder denial of that name. It has a file-write side effect, serializes with conflicting work, and is excluded from read-only delegated-agent tool sets. Tool activity shows the destination; successful results report path and byte count without echoing the saved report.

## Resource limits

Operational budgets, output truncation, transport limits, and TUI buffers can be configured. See the [resource-limit reference](operations/resource-limits.md) for every new key, defaults, units, trusted-only sections, and interactions between service limits and outer tool limits. Restart after editing startup-scoped settings.

### Working with images

Ask the agent to locate a likely image by filename/path and inspect it with `read_file`, for example “Find the checkout screenshot and explain the layout.” Discovery searches paths and metadata; it does not perform an unbounded visual scan of the repository. `read_file` defaults to `mode: "auto"`; `mode: "image"` requires PNG/JPEG and `mode: "text"` rejects raster input. Image reads return real pixels plus a scoped artifact ID, without invented line numbers. Text ranges and snapshot options apply only to text.

PDFs also work with `read_file`: ask “Describe the diagrams in report.pdf.” Pages are rendered as images so the model can read selectable text, scanned pages and diagrams. The default reads the first page; the agent can request `startPage` and `maximumPages` (1–4) and follow the returned continuation. Rendering defaults to 144 DPI and a 1600-pixel longest edge. Increase `tools:readFile:pdfRenderDpi` (positive integer) and `tools:readFile:pdfRenderMaxDimension` (1–8192 pixels) for dense text or large drawings. Rendering preserves aspect ratio within the configured bounds and the 16,777,216-pixel image limit; encoded pages must still fit 5 MiB. Use a model with Image input enabled. The original PDF obeys `tools:readFile:maxBytes` (5 MiB by default), and rendered pages share ordinary image/context limits. Encrypted PDFs need an unlocked copy. The output shows bytes read rather than text line numbers. PDF writing, direct PDF clipboard attachments, and exact text extraction are not provided by this read path.

In TUIKit, press **Ctrl+Alt+V** to paste an image. Ctrl+V and Shift+Insert retain ordinary text paste. The output shows the paste shortcuts once when the composer first becomes editable. While capture/import runs, the output shows **Attaching image ...** and additional image paste attempts are ignored. Image paste becomes available again after success or failure. Each attached PNG/JPEG image adds an output entry with MIME type, dimensions and byte size; the composer shows the current attachment count. F9 opens the attachment menu to inspect/remove images or choose **Paste image from clipboard**. Submit text with attachments or an image alone. Images are accepted only in the ordinary conversation composer; steering, slash commands and secondary prompts explain their text-only restriction. The `/quit` command exits even with pending or failed image attachments; shutdown releases unsubmitted attachments. Other slash commands require removing attachments first. Failed image submissions remain recoverable. If a newer draft exists, F9 offers recovery, discard, or current-attachment management before another submission. Clipboard capture never runs in the background.

Image paste uses the explicit Ctrl+Alt+V shortcut across terminals. Text paste, including empty terminal paste events, never reads or attaches an image. No terminal settings changes are required.

Windows capture uses the local Windows Forms clipboard on an STA helper and freezes bitmap pixels to PNG. macOS uses AppKit PNG/JPEG representations; Linux requires `wl-paste` or `xclip` offering `image/png` or `image/jpeg`. Ordinary text fallback remains available. Remote terminals cannot forward local bitmap clipboard contents automatically; copy the image to the repository and ask for `read_file`. Native macOS/Linux clipboard smoke coverage may require a local desktop session; see plan 120's verification record.

Bounds are 5 MiB encoded per image, 8192 pixels per dimension, 16,777,216 decoded pixels, eight attachments and 20 MiB encoded per request, and a default 512 MiB retained image budget per store, configurable with `persistence:maximumRetainedImageBytes` (positive integer bytes). Removing the last draft reference reclaims its body immediately unless another session or retained archive still owns it. Quota admission also reclaims unowned bodies left behind by earlier cleanup, independently of age-based retention. Repository reads also obey the configured `read_file` input-file limit (5 MiB by default, configurable with `tools:readFile:maxBytes`). Animated PNG, SVG and other unapproved formats are rejected. The host does not resize repository or exported images. A conservative image-token allowance may impose a tighter model-context limit.

Age alone does not replace an included image with an artifact ID: the reference identifies the attachment but does not show the model its pixels. When retained conversation images would exceed the request image count or byte limit, the host omits the oldest historical pixels before provider validation. Historical text and artifact IDs remain with an explicit omission receipt; current attachments and tool images take priority. The same selection runs when later tool results fill the available image capacity. If current attachments and already delivered tool images leave insufficient room, new tool pixels are omitted with explicit artifact-ID receipts; the run continues and the original file metadata remains visible. Multipage results can include only the pages that fit. Admitted child-tool image evidence remains recoverable after compaction.

To save an admitted image, ask the agent to invoke `write_file` with `artifactId` and a `.png`, `.jpg` or `.jpeg` destination matching the validated format, inside the authorized repository scope or active scratchpad, or a trusted external output folder (`.inbox` remains the recommended report location). `artifactId`, `content` and `useLastResponse` are mutually exclusive. Existing overwrite, path, trust, tool-policy and activity behavior applies. Bytes are copied exactly. Artifact IDs are session-scoped; children can export only images admitted into their assignment or acquired by their own tools.

Images may contain visual secrets that text sanitization cannot remove. Artifact bytes remain outside transcript text, search/embedding input and raw-model JSON logs. Conversation references survive resume and clone; removing a restored draft does not revoke archived ownership. Existing body/session retention releases expired references, while live composers/runs pin their sessions. Missing, expired or corrupt content requires a fresh read or paste. The image migration is additive; older builds cannot understand image-bearing sessions and should not be used to modify them.

Current compiled providers support image input when explicitly enabled. None advertises native image generation. The tested host output/export path is ready for a verified output adapter, but generation is not currently a live feature.

## C# scratchpad file access

The optional `csharp_script` tool requires an active session scratchpad. Its file API reads data from the scratchpad and authorized repository inputs, plus explicit `tools.readFile.allowedFolders` grants from trusted permission configuration. These external data-read grants do not authorize external script source: `scriptPath` must remain inside the repository and current read scope. This list defaults to empty and follows normal source validation, enforced restrictions, and child scope narrowing. `read_file` shares the same read grants; export write folders do not imply reads. Script outputs stay in the scratchpad and are deleted with the session. Python scripting is prohibited; containers are the planned future execution sandbox. See [C# scripting](operations/csharp-scripting-execution.md) for the on-demand API reference.
