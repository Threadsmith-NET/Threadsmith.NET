# Shell command policy

`run_process` requires command permission or exact user approval. By default, an action with no matching ordinary rule requires approval. Allowing the outer shell in `tools.allowedExecutables` is necessary but does not authorize its contents. Every static action in a pipeline or sequence must pass before any action starts. This is application authorization, not an OS or network sandbox.

## Migration / unreleased behavior change

Uncovered commands now request Once/Session/Deny approval by default instead of being denied without prompting. Set the machine/user Boolean `tools.runProcess.alwaysAskForUncoveredCommands` to `false` to retain the previous behavior. This changes no explicit rule outcome or mandatory restriction.

Shell admission is no longer an executable-list fallback. For `run_process`, `tools.allowedExecutables` admits the selected outer shell. Command policy alone controls the commands inside it. Other tools retain their executable-list checks. Replace obsolete command-policy lists with explicit machine/user rules. Do not copy policy into repository or session configuration. No automatic configuration migration runs. An explicit Allow removes only command-policy approval, not other host authorization or mandatory tool review. Back up trusted configuration before changing it, then reload or reopen the repository.

## Isolated candidate checks

The `validate_command_policy` tool appears under **Native Skill Tools**. It is non-essential and disabled by default. Enable it through ordinary tool controls for direct use. Normal tool policy still applies.

Supply a policy subtree as `policyJson`, the intended `user` or `machine` layer, current host platform, supported shell, an existing absolute working directory, and 1–32 complete examples with unique `id`, `command`, and `expectedOutcome` fields. Omit `policyJson` for preparation only. Limits are 8,192 characters per command, 64 KiB aggregate command UTF-8, and 64 KiB candidate UTF-8. An optional supplied `allowedExecutables` list checks only the outer shell.

The tool uses the existing shell preparation and policy engine. It does not launch commands, read script bodies or active policy sources, write configuration, activate policy, or create grants. It compiles only the supplied candidate against an empty baseline. Installed defaults, other layers, and saved grants are not checked. The live `alwaysAskForUncoveredCommands` fallback does not apply. Unmatched candidate actions still deny. Missing override targets fail compilation. A matching shell profile is needed for ordinary candidate rules.

Results include parse and compile status, candidate diagnostics, each prepared action, complete-command outcomes, expected comparisons, and unassessed checks. An expected `AlwaysDeny` requires an explicit denial; preparation failure, conflict, or unmatched/default denial cannot count as a match. `CandidateDigest` identifies exact candidate UTF-8 bytes; `ExampleSetId` identifies examples, context, and observed bindings. Changed inputs need new checks. An isolated passing result is not permission, activation, installed-layer compatibility, or proof of general safety. Coverage-limit results do not support a validation claim.

## Guided authoring with the maintained skill

The maintained native `command-policy-authoring` skill uses the configured model to draft a policy with you. It requires only `validate_command_policy` and `ask_user`, and inherits no other tools. These dependencies can be available inside the skill while disabled for ordinary conversation; package enablement, policy, trust, approvals, and caller restrictions still apply. Direct validation does not require the skill.

### Quick start

1. Open the repository whose root should provide the example working directory. Make sure the intended shell is installed and the maintained skill is enabled and compatible with the selected model.
2. Ask naturally, for example: “Use the command-policy-authoring skill to draft a user policy for Windows PowerShell (`powershell`) that prompts for `Get-Content` and offers allow for session, with no directory restriction. Check `Get-Content -Path example.txt` against `ApprovalRequiredSession`.” You do not need to prepare JSON for conversational use.
3. Alternatively, inspect and invoke the package manually with `/skills` as below. Keep the JSON input on one line; everything after the selector is parsed as one input document. Use the version shown by your installed catalog.
4. Answer any necessary clarification questions. Review the returned `status`, candidate, example comparisons, warnings, and outstanding items. Do not treat an `incomplete` draft as ready to install.
5. If the result meets your requirements, follow [manual merge and activation](#manually-merge-an-authored-proposal). Authoring itself changes no permissions.

This manual example requests approval every time for Git commands:

```text
/skills inspect Maintained:command-policy-authoring@1.0.0
/skills use Maintained:command-policy-authoring@1.0.0 {"request":"Require approval every time for Git commands in user configuration, with no directory restriction.","shell":"pwsh","layer":"user","examples":[{"command":"git status","expectedOutcome":"ApprovalAlwaysRequired"}]}
```

| Input | What to supply |
| --- | --- |
| `request` | Required. Describe the commands, approval choices, destination layer, and any directory restriction. |
| `shell` | Optional initially. Use the actual shell key: `powershell` for Windows PowerShell, `pwsh` for PowerShell 7, or another supported shell. They are separate profiles. |
| `layer` | Optional initially. Choose `user` for personal policy or `machine` for administrator-managed policy. |
| `workingDirectory` | Optional existing absolute directory for preparing examples; defaults to the active repository root. It does not restrict rule scope. |
| `examples` | Optional initially. Supply up to 32 objects with `command` and `expectedOutcome` from the [outcome table](#outcomes-and-approval). Include representative allowed, denied, and approval cases as needed. Do not add validator-only example IDs to skill input. |

Only `request` is required to start; the skill collects necessary missing details. For model-driven use, the model discovers and inspects the package with `inspect_skill`, then passes a native input object to `invoke_skill`. The skill does not inherit the parent conversation, so the invocation must carry the requirements and examples.

Manual completion displays the authoritative candidate and validation fields beside the readable instructions. The model does not need to repeat the candidate in prose. If you change or remove a retained example, the skill asks for the exact replacement set as free text in the input example shape, such as `{"examples":[{"command":"git status","expectedOutcome":"Allow"}]}`. Include all retained examples. Only an actual answered clarification can replace that baseline; ordinary prose or a model-generated option label cannot. The revised set needs a fresh check. If an exact necessary revision cannot be collected within question limits, the result stays incomplete.

This example assumes PowerShell 7 and Git are installed. Choose a supported shell for your host. The skill prepares the example; it does not run it. For conversational use, ask to use the command policy authoring skill and pass complete requirements and examples. Only `request` is required initially. The skill asks for necessary missing or unclear answers, corrects failures, and repeats validation after candidate or example changes within one execution. It must not weaken expectations to pass. Normal budgets and cancellation remain in effect. Headless and child surfaces cannot collect answers; a required dependency still needs an eligible clarification surface.

Omitting `workingDirectory` means the active repository root, not process cwd. A supplied directory must be an existing absolute path. If neither is available, the skill reports missing context rather than guessing. This is example context, not policy scope: a rule without a directory matcher can apply across repositories at user/machine scope. A repository-only request needs an explicit WorkingDirectory matcher.

Output contains `status`, `warnings`, `outstandingItems`, and readable `instructions`, plus `policyJson` and `validation` when available. `validated` requires the exact candidate and complete retained examples from an observed validator call in this execution. Fabricated, stale, altered, and partial claims fail the normal output correction path. `incomplete` can complete the skill normally; it is not checked policy. Unavailable optional fields are omitted, not null. Cancellation can end execution without structured final output.

Authoring is not local-only: requirements, examples, drafts, and clarification answers can reach the configured provider under normal privacy and persistence rules. Do not supply secrets. Active machine/user rules and saved grants are not read; installed-layer integration is not checked. Outer eligibility remains unassessed without a supplied list. Passing examples do not prove general safety or exact-command scope. Directory rules include descendants but do not confine file arguments or later behavior. Script permissions do not check contents; aliases do not bind fixed implementations. No examples are launched, no configuration written or activated, and no grants created.

### Example: Get-Content with allow for session

On Windows with Windows PowerShell installed, invoke:

```text
/skills use Maintained:command-policy-authoring@1.0.0 {"request":"Prompt for Get-Content in Windows PowerShell with once, allow for session, or deny choices, but no permanent approval. Use user configuration with no directory restriction.","shell":"powershell","layer":"user","examples":[{"command":"Get-Content -Path example.txt","expectedOutcome":"ApprovalRequiredSession"}]}
```

`example.txt` is illustrative: the validator prepares the command without reading the file or running `Get-Content`. A suitable candidate has this shape; this static documentation example is **not a recorded validation result**:

```json
{
  "schemaVersion": 1,
  "platforms": {
    "windows": {
      "shells": {
        "powershell": {
          "rules": [
            {
              "id": "authored-get-content-session-review",
              "policy": "ApprovalRequiredSession",
              "matchers": [
                { "type": "executable", "value": "Get-Content" }
              ]
            }
          ]
        }
      }
    }
  }
}
```

`ApprovalRequiredSession` offers **Once**, **this session**, or **deny** when approval is required; it does not automatically grant session permission. A session approval covers the exact invocation and context, not every `Get-Content` command. The rule itself matches the command name with any arguments and paths, not just `example.txt`, and has no repository restriction. It does not separately authorize aliases such as `gc` or `cat`.

Review and merge the returned subtree into trusted user `tools.runProcess.commandPolicy`, preserving existing arrays and checking for rule conflicts. The selected outer shell must also be permitted by `tools.allowedExecutables`. For policy-only changes, wait until idle, then run:

```text
/command-policy powershell reload
/command-policy powershell inspect
```

For PowerShell 7, request `shell: "pwsh"`, use a `pwsh` policy profile, and reload/inspect `pwsh` instead. Recheck the candidate for that host/shell pair; a Windows PowerShell result does not validate PowerShell 7. Changing the selected shell or its executable-list admission requires a restart, not just a policy reload.

### Manually merge an authored proposal

`policyJson` is the schemaVersion 1 subtree at `tools` → `runProcess` → `commandPolicy`, not a full configuration file. Review existing trusted machine/user configuration yourself and preserve unrelated settings. Do not put it in repository configuration. A same-ID rule is a complete replacement, including argument-deny expressions. Different-ID conflicting outcomes require explicit `overrides`, not array order. Isolated compilation cannot resolve absent override targets or prove compatibility with installed rules or machine constraints. Any later candidate edit needs another check.

Ordinary configuration arrays replace rather than append. Preserve complete existing arrays; never replace one with a partial generated list. List outer-shell additions separately at `tools.allowedExecutables`. Only the selected outer shell needs that entry; inner commands and scripts use command policy. The skill does not read or edit the installed list or invent user-specific configuration paths. Use the documented locations below; profile isolation can change them.

For policy-only changes, wait for idle and use `/command-policy <shell> reload`, then inspect. Restart after shell or outer-list changes. These are manual steps, not effects of authoring. See [apply and diagnose changes](#apply-and-diagnose-changes).

## Configuration and ownership

Define `tools.runProcess.commandPolicy` only in machine or user configuration. Repository, session, per-repository user, environment and CLI sources cannot define it. Obsolete `denyList`, `allowList` and `webAccess` shapes are rejected. The old `requireApproval` Boolean neither authorizes unmatched actions nor forces approval on a new explicit Allow. Independently configured `tools.requireApproval` remains mandatory.

### Approval for uncovered commands

`tools.runProcess.alwaysAskForUncoveredCommands` defaults to `true`. Set this Boolean only in machine or user configuration, beside `commandPolicy`, not inside it. Repository, session, per-repository user, environment, and CLI sources cannot define it.

When no ordinary rule matches, `true` uses the existing approval flow with `ApprovalRequiredSession`: **Once**, **this session**, or **deny**. It never offers **Always** and writes no persistent approval or configuration. A session grant covers only the exact invocation and context described under [outcomes and approval](#outcomes-and-approval), not a command name or command group. Headless execution without an approval handler denies the request.

Set the value to `false` to deny uncovered actions without a prompt. The machine outer `enforced` block can lock this fallback off with `false`. An enforced `true` cannot change an effective trusted `false` to `true`.

For example, this machine restriction locks the fallback off:

```json
{
  "enforced": {
    "tools": {
      "runProcess": { "alwaysAskForUncoveredCommands": false }
    }
  }
}
```

The fallback does not replace matching ordinary outcomes. Explicit denials, unresolved conflicts, argument-deny matches, analysis errors, unsupported grammar, and failure to meet `requireEnforcedMatch` remain blocking. Machine approval constraints and mandatory tool review can further restrict the choices. Every action must pass before any part of a compound request starts.

### Command-policy document

The document has `schemaVersion: 1`, a source-wide `common` profile, and a `platforms` map keyed by `windows`, `macos`, or `linux`. A platform profile contains platform-common lists and a `shells` map. Shell keys are `cmd`, `powershell`, `pwsh`, `bash`, `sh`, and `zsh`, subject to the actual host platform. Each layer has:

- `rules`: complete rules keyed by stable `id`; more specific/user layers replace the same ordinary ID.
- `disabledRuleIds`: explicit removal of inherited ordinary rules.
- `alwaysAllow`: exact remembered user approvals; generated by the approval flow, not a broad executable permission. More-specific profiles replace inherited grants with the same ID.
- `enforced` and `requireEnforcedMatch`: machine-only constraints, with optional closed-set membership. They do not supply ordinary permission.

A rule has `id`, `policy`, nonempty AND-composed `matchers`, optional `overrides`, and optional `denyArgumentsMatching` (an array of regex strings). Missing override IDs, cycles, unresolved outcome conflicts and invalid matcher or pattern definitions fail closed. Validation includes inactive profiles. Path roots in platform and shell profiles use the declared platform's absolute-path syntax, even on another host; source-wide `common` roots use the current host's syntax. Filesystem normalization and containment remain host-native for active rules. Old `argumentPrefix`, `argumentSchema` and `schema` fields are no longer supported; replace argument grammars with optional deny expressions.

## Outcomes and approval

| Outcome | Choices |
| --- | --- |
| `Allow` | Execute without a command prompt, subject to other host gates. |
| `AlwaysDeny` | Deny without prompting. |
| `ApprovalRequired` | Once, this session, always going forward, deny. |
| `ApprovalRequiredSession` | Once, this session, deny. |
| `ApprovalAlwaysRequired` | Once, deny. |

Always is offered only for an eligible explicit `ApprovalRequired` outcome when coordinated user publication is available. The uncovered-command fallback never offers Always. Headless or unattached approval has no assumed consent. The strictest command scope and mandatory generic review produce one prompt. Approvals cover exact command, resolved targets, submitted argument syntax, directory, frozen initial environment and rule semantics. They cannot override denial or enforced constraints. Once cannot replay; live grants reset on session and authority transitions and are not restored from resume/clone state.

The approval modal shows command, directory, shell/targets, outcome, sources, revision and correlation identity. Those details are not model-tool output.

A pending Always response is reserved before saving. Only its own correlated authority refresh can preserve its launch continuation. A session reset or unrelated refresh denies that continuation, even if the save later succeeds. Resetting live approvals does not roll back an accepted persistent approval or unrelated settings: use saved-approval revocation to remove it. A disk-committed approval can therefore remain saved while the originating invocation is denied. The existing primary operation scope carries completed, correlated publications to later parent and child rounds. Each round retains its own captured restrictions. This does not upgrade queued requests or unrelated operations. The user-only completion surface reports the save/activation receipt separately from the current continuation. If a save throws or is cancelled without a completed receipt, it reports the uncertainty and asks the user to inspect saved approvals before retrying. Model-facing rejection stays generic.

## Configuration examples

These examples are configuration data to edit manually, not commands to run. Merge their `tools` members into the existing file; do not replace unrelated provider, MCP, memory, or permission settings.

To generate a proposal for your own requirements, use the [command-policy-authoring quick start](#quick-start). The [Get-Content session-review example](#example-get-content-with-allow-for-session) shows a skill invocation, illustrative policy subtree, and reload commands. The skill returns only the `commandPolicy` subtree, unlike the full configuration wrappers below.

| Source | File | Use |
| --- | --- | --- |
| User | `~/.threadsmith/config.json` (`%USERPROFILE%\.threadsmith\config.json` on Windows) | Personal ordinary rules and saved exact approvals. |
| Machine | `<CommonApplicationData>/Threadsmith/config.json` (`%ProgramData%\Threadsmith\config.json` on Windows) | Shared ordinary defaults and administrator-enforced constraints. |

`CommonApplicationData` is the .NET platform folder used by the host. An isolated user profile changes these locations; see the [user guide](../user-guide.md#effective-configuration-preflight) for profile isolation. Command policy does not belong in the checkout's `.threadsmith/config.json` or the per-repository `permissions.json` file.

For `run_process`, the outer `tools.allowedExecutables` array must include **the selected shell only**. Executables, scripts, cmdlets, and aliases inside the command use command policy; they need no duplicate entries in this array. Higher-precedence ordinary arrays replace lower arrays; extend your existing list deliberately. Adding a name here does not itself allow a command. Tool enablement, repository trust, mandatory tool approval, and enforced restrictions still apply.

### User example: allow inspection, review changes, deny selected operations

Merge this into user `config.json`. It selects PowerShell 7 (`pwsh`) and a host-owned 600-second default, bounded at 1,200 seconds. Adjust those operational settings to your environment; the model has no timeout argument.

```json
{
  "tools": {
    "allowedExecutables": [
      "pwsh", "git", "dotnet"
    ],
    "runProcess": {
      "shellExecutable": "pwsh",
      "defaultTimeoutSeconds": 600,
      "maxTimeoutSeconds": 1200,
      "commandPolicy": {
        "schemaVersion": 1,
        "common": {
          "rules": [
            {
              "id": "git-review",
              "policy": "ApprovalRequiredSession",
              "overrides": ["git-standard"],
              "matchers": [
                { "type": "executable", "value": "git" },
                { "type": "exact", "fact": "CommandKind", "value": "external" }
              ],
              "denyArgumentsMatching": ["(?i)(^| )(reset|clean|push)( |$)"]
            }
          ]
        },
        "platforms": {
          "windows": {
            "shells": {
              "pwsh": {
                "rules": [
                  {
                    "id": "inspect-processes-and-files",
                    "policy": "Allow",
                    "matchers": [
                      { "type": "valueSet", "fact": "ExecutableName", "ignoreCase": true, "values": ["Get-Process", "Get-ChildItem", "gci"] },
                      { "type": "exact", "fact": "CommandKind", "value": "shell-command" }
                    ]
                  },
                  {
                    "id": "create-with-review",
                    "policy": "ApprovalRequired",
                    "matchers": [{ "type": "executable", "value": "New-Item" }]
                  },
                  {
                    "id": "delete-with-review-every-time",
                    "policy": "ApprovalAlwaysRequired",
                    "matchers": [{ "type": "executable", "value": "Remove-Item" }],
                    "denyArgumentsMatching": ["(?i)(^| )-Recurse(:| |$)"]
                  },
                  {
                    "id": "deny-directory-changes",
                    "policy": "AlwaysDeny",
                    "matchers": [{ "type": "executable", "value": "Set-Location" }]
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

Expected command-policy decisions, before independent host gates:

| Request | Result |
| --- | --- |
| `dotnet --version` | Allowed by the shipped `dotnet-standard` rule. |
| `Get-Process` | Allowed without command approval. |
| `Get-ChildItem -LiteralPath src` or `gci -LiteralPath src` | Allowed; both spellings are explicitly configured. |
| `git status` | Approval offers Once, this session, or deny. A remembered grant covers that exact context, not all Git commands. |
| `git diff` | A different exact invocation; a saved `git status` grant does not cover it. |
| `git reset --hard`, `git clean -fd`, or `git push` | Denied by the argument expression, without an approval option. |
| `New-Item -ItemType File -Path .inbox/policy-demo.txt` | Approval can offer Once, this session, always going forward, or deny. Always requires the attached user publication flow. |
| `Remove-Item -LiteralPath .inbox/policy-demo.txt` | Fresh Once/deny approval every time; session and permanent grants are not offered. |
| `Remove-Item -Recurse .inbox/policy-demo` | Denied by the argument expression even if deletion would otherwise be approvable. |
| `Set-Location src` | Explicitly denied without prompting. |
| `Get-Service` | No ordinary rule matches. By default, approval offers Once, this session, or deny; Always is not offered. With `alwaysAskForUncoveredCommands: false`, it is denied without a prompt. |
| `Get-Process \| Get-ChildItem` | Passes command policy when both commands are allowed. PowerShell handles the pipeline and parameter binding. |
| `git status; dotnet --version` | An external-only compound can be admitted, with combined exact approval. Every action must pass before either starts. |

The examples assume the named cmdlets/aliases are unresolved external names. If PATH contains a native executable of the same name, native binding takes precedence and the `shell-command` inspection rule does not authorize it. A permitted but nonexistent alias fails in the shell; permission does not create an alias.

The deny expressions are literal joined-argument text filters, **not** Git or PowerShell parameter parsers. The `-Recurse` example does not recognize every abbreviation or equivalent operation. The Git expression can also match the same words in harmless argument text. Admitted commands retain ambient account authority; these examples do not confine file access to the repository or prevent a permitted build from deleting files.

### Change or disable a shipped rule

Adding a second matching rule with a different outcome is not an implicit priority rule. It creates a conflict unless `overrides` explicitly resolves it. The `git-review` example overrides the outcome of the shipped `git-standard` rule while retaining its applicable argument-deny expressions.

To require approval for .NET CLI commands too, add this complete rule to the user example's `common.rules` array:

```json
{
  "id": "dotnet-review",
  "policy": "ApprovalAlwaysRequired",
  "overrides": ["dotnet-standard"],
  "matchers": [
    { "type": "executable", "value": "dotnet" },
    { "type": "exact", "fact": "CommandKind", "value": "external" }
  ]
}
```

A same-ID ordinary rule is a **complete replacement**, not a patch: replacing `git-standard` without copying its argument-deny expressions removes those ordinary restrictions. `disabledRuleIds` removes an inherited ordinary rule entirely. To remove the shipped .NET permission instead of reviewing it, add `"disabledRuleIds": ["dotnet-standard"]` to `common` and do not add `dotnet-review`. Leaving `dotnet` in the outer executable list does not restore the missing command permission. With the default uncovered-command fallback, a valid unmatched .NET invocation can instead require exact session-only approval. To deny it without a prompt, add an explicit denial or disable the fallback. Remove rules that override a disabled ID as well; unresolved override IDs invalidate configuration.

The user example's ordinary `common.rules` and platform/shell rules can also be placed in machine configuration as shared defaults. User ordinary rules can replace or disable ordinary machine rules. Use machine `enforced` constraints when users must not weaken a restriction.

### Machine example: mandatory denial and per-invocation review

Merge this into the **machine** configuration. It can be combined with the user example above. Machine constraints restrict otherwise authorized commands; they do not grant ordinary permission.

```json
{
  "tools": {
    "runProcess": {
      "commandPolicy": {
        "schemaVersion": 1,
        "common": {
          "enforced": [
            {
              "id": "organization-deny-remove-item",
              "policy": "AlwaysDeny",
              "matchers": [{ "type": "executable", "value": "Remove-Item" }]
            },
            {
              "id": "organization-review-dotnet",
              "policy": "ApprovalAlwaysRequired",
              "matchers": [
                { "type": "executable", "value": "dotnet" },
                { "type": "exact", "fact": "CommandKind", "value": "external" }
              ]
            }
          ]
        }
      }
    }
  }
}
```

With both examples loaded, `Remove-Item` is denied despite the user's approval rule, and `dotnet --version` requires fresh Once/deny approval despite the shipped Allow. The user's Git review and inspection rules continue to operate. A user Allow, saved approval, `disabledRuleIds`, or ordinary `overrides` cannot remove these machine constraints. The denial matches the configured literal name; it is not a sandbox against equivalent operations through other admitted commands.

Put command constraints in `tools.runProcess.commandPolicy.common.enforced` (or the corresponding machine platform/shell profile). **Do not wrap a command-policy document in the top-level `enforced.tools.runProcess.commandPolicy` path**; that shape is rejected.

To disable the entire model tool at the machine level, the separate top-level permission restriction is supported:

```json
{
  "enforced": {
    "tools": { "deny": ["run_process"] }
  }
}
```

### Machine example: require membership in a closed set

As an alternative machine command-policy subtree, use:

```json
{
  "schemaVersion": 1,
  "common": {
    "requireEnforcedMatch": true,
    "enforced": [
      {
        "id": "organization-dotnet-member",
        "policy": "Allow",
        "matchers": [
          { "type": "executable", "value": "dotnet" },
          { "type": "exact", "fact": "CommandKind", "value": "external" }
        ]
      },
      {
        "id": "organization-process-inspection-member",
        "policy": "Allow",
        "matchers": [{ "type": "executable", "value": "Get-Process" }]
      }
    ]
  }
}
```

Place this object at machine `tools.runProcess.commandPolicy`, replacing the previous machine command-policy example. With the user example retained, `dotnet --version` and `Get-Process` have both ordinary permission and machine membership. `git status` and `Get-ChildItem` are denied for lacking membership. An enforced `Allow` is membership only: each command still needs ordinary permission or eligible uncovered-command approval, and the outer shell needs executable-list permission. This closed set also prevents user rules from expanding the admitted name set.

### Limit a cmdlet rule by working directory

To narrow the user example's deletion rule, replace that complete rule with:

```json
{
  "id": "delete-with-review-every-time",
  "policy": "ApprovalAlwaysRequired",
  "matchers": [
    { "type": "executable", "value": "Remove-Item" },
    { "type": "path", "fact": "WorkingDirectory", "values": ["C:\\source\\repos\\Example"] }
  ],
  "denyArgumentsMatching": ["(?i)(^| )-Recurse(:| |$)"]
}
```

The path matcher includes the named directory and its descendants. Replace the example root with the intended absolute path using the profile's platform syntax. This checks the **working directory**, not file paths in arguments: an absolute argument can still name a file elsewhere. Other ordinary rules must not independently allow the same operation if this restriction is intended to be exclusive. Outside the directory, an unmatched action can still use uncovered-command approval. Disable that fallback or use an explicit denial if approval outside the directory must be blocked.

### CMD, Windows PowerShell, and Unix shells

Rules under `windows.shells.pwsh` do not automatically apply to `powershell` or `cmd`. For Windows PowerShell, select `shellExecutable: "powershell"`, include `powershell` in the outer list, and place its cmdlet rules under `windows.shells.powershell`.

For CMD, this standalone user command-policy subtree allows the literal `dir` builtin:

```json
{
  "schemaVersion": 1,
  "platforms": {
    "windows": {
      "shells": {
        "cmd": {
          "rules": [
            {
              "id": "cmd-directory-inspection",
              "policy": "Allow",
              "matchers": [
                { "type": "executable", "value": "dir" },
                { "type": "exact", "fact": "CommandKind", "value": "shell-command" }
              ]
            }
          ]
        }
      }
    }
  }
}
```

Set `tools.runProcess.shellExecutable` to `cmd` and include `cmd` in `tools.allowedExecutables`. The rule covers `dir src`, `dir src & dir tests`, and `dir src > listing.txt`. Each command in a sequence must pass policy before any command or redirection starts.

For Bash/sh/zsh, use the actual `linux` or `macos` platform and matching shell key. Include the selected shell in the outer list. Use command rules for external executables and literal builtin names. These JSON profiles do not establish that a shell is installed or that a dialect has been validated on your platform. The same literal-name rules and uncovered-command approval setting apply. Each supported pipeline or sequence is checked before launch.

### PowerShell and shell script files

`run_process` supports existing `.ps1` and `.sh` files through the normal command-policy and approval pipeline. For example:

```text
./eng/release/Test-SourceDocumentation.ps1
pwsh -NoProfile -File ./eng/release/Test-SourceDocumentation.ps1
bash -- ./eng/check.sh
```

Use the selected outer shell's literal quoting rules; PowerShell needs `&` before a quoted direct script path. Relative script paths resolve against the admitted working directory, not PATH. Files must exist. Direct `.ps1` calls use the selected PowerShell engine, or `pwsh` when the outer shell is not PowerShell. Direct `.sh` calls use the selected Bash/sh/zsh engine, or `bash` otherwise. The script need not have executable permission; its interpreter reads it. Explicit interpreter calls select that engine instead of a shebang.

Each call has **two independently authorized actions**: the absolute interpreter with its normalized complete argv, and the absolute script with `CommandKind: script`. The script's `ExecutableName` includes its extension, and its `Arguments` contain only the literal script arguments. Only the outer shell needs an entry in `tools.allowedExecutables`. The interpreter and script use command rules. Each action needs matching ordinary permission or eligible uncovered-command approval. No interpreter or script is automatically allowed. Either action can use any normal outcome; the strictest applicable approval scope produces one prompt, and denial prevents the entire request from launching.

For example, merge these rules into trusted user `tools.runProcess.commandPolicy.common.rules`, and keep `pwsh` in the existing outer executable list:

```json
[
  {
    "id": "powershell-script-interpreter",
    "policy": "Allow",
    "matchers": [{ "type": "executable", "value": "pwsh" }]
  },
  {
    "id": "review-documentation-script",
    "policy": "ApprovalRequired",
    "matchers": [
      { "type": "executable", "value": "C:\\source\\repos\\Threadsmith\\eng\\release\\Test-SourceDocumentation.ps1" },
      { "type": "exact", "fact": "CommandKind", "value": "script" }
    ]
  }
]
```

Replace the absolute example path with your checkout. Choose `Allow`, `AlwaysDeny`, or another approval outcome deliberately. Bash/sh/zsh scripts use the same rule shape with their interpreter and `.sh` filename. An `executable` matcher can select either the complete script path or its filename. A filename rule applies to that name at **any explicitly supplied path**; use full paths, or a `ResolvedExecutable` path matcher combined with an `ExecutableName` glob such as `*.ps1`, to restrict a directory. Script filenames do not need outer executable-list entries. An explicitly absolute interpreter operand needs a rule matching its full path, as for other `explicit-external` commands.

PowerShell wrappers admit exact `-File`, optionally preceded by `-NoLogo`, `-NoProfile`, or `-NonInteractive` (case-insensitive). Bash/sh/zsh wrappers admit a script operand, optional `--`, and the individual flags `-e`, `-u`, `-x`, `-v`, or `-f`; Bash also admits `--noprofile` and `--norc`. Preparation adds no-profile/noninteractive startup flags where supported and pins both targets in the frozen environment. Unknown flags, abbreviations, combined flags, stdin scripts, inline `-Command`/`-EncodedCommand`/`-c`, and other unanalyzed shell modes remain denied. Native argument quoting restrictions still apply.

Script rules, machine constraints, argument-deny expressions, exact remembered approvals, cancellation, progress, and completion use the existing execution path. Script argument-deny expressions see only script arguments; interpreter expressions see the normalized interpreter argv, including startup flags and the absolute script operand. Scripts may participate in compounds, but every action must pass before any part starts.

Permission approves the path and invocation, **not a content hash or the script's downstream operations**. Script contents, imports, subprocesses, filesystem access, and network access are not analyzed or confined. File replacement races and ambient account authority remain, just as for approved native programs.

### Apply and diagnose changes

1. Merge into the correct trusted file and preserve existing arrays/settings. Verify the selected shell and outer executable names.
2. Restart after changing `shellExecutable`, runtime timeout settings, tool enablement, or the outer executable ceiling. For command-policy-only edits, wait for idle execution and use `/command-policy pwsh reload` (substitute the selected shell key).
3. Run `/command-policy pwsh inspect` to check sources, revision, and rule IDs. Its bounded preview is not a full dump of every matcher.
4. Try a harmless, permitted single action first. Then verify an approval case and a denied case. Headless execution cannot answer an interactive approval prompt.
5. If a request is denied, check tool/trust/outer-list authority, explicit denials, conflicting outcomes, machine constraints, argument-deny expressions, analysis errors, and unsupported shell grammar. Approval cannot repair these denials. For an uncovered action, also check `alwaysAskForUncoveredCommands` and whether an approval handler is available.
6. To change remembered decisions, use `/command-policy pwsh reset-session` or `/command-policy pwsh revoke <id>`. Editing a rule can invalidate prior exact grants; granting one command does not authorize its aliases, other arguments, or a compound request.

## Matchers

Top-level matchers are AND. `allOf` and `anyOf` have nonempty `matchers` arrays. Matchers select command facts, not command-specific argument grammars.

| Type | Fields and meaning |
| --- | --- |
| `exact`, `glob`, `regex` | Scalar `fact` plus `value`; regex uses bounded non-backtracking matching. |
| `valueSet` | Scalar `fact` plus finite `values`. |
| `executable` | Exact external identity or literal shell command name in `value`. PowerShell shell names are case-insensitive on every OS; other names use host case semantics. |
| `path` | `ResolvedExecutable` or `WorkingDirectory` fact, with absolute containment roots in `values`. |

Matcher kinds are a closed host enum. The JSON boundary accepts only the exact names in the table; numeric values, numeric strings, wrong casing and unknown names are rejected, including in unused branches. Scalar facts are `Platform`, `Shell`, `ExecutableName`, `ResolvedExecutable`, `CommandKind`, and `WorkingDirectory`. A matching command rule permits arguments unless an applicable deny expression matches. Unknown fields/types, incompatible combinations, empty groups, malformed regexes and exceeded bounds are rejected.

### Commands without executable files

Cmdlets, built-ins and literal aliases use the same rules, outcomes, approvals and argument-deny expressions as executables. The existing `executable` matcher name is retained for compatibility. For example, a PowerShell shell-profile rule can contain:

```json
{
  "id": "process-inspection",
  "policy": "Allow",
  "matchers": [{ "type": "executable", "value": "Get-Process" }],
  "denyArgumentsMatching": ["(?i)(^| )private-process( |$)"]
}
```

Only the selected shell needs an entry in `tools.allowedExecutables`. Command names use these rules, including glob or regex groups. Unmatched commands require exact session-only approval by default, subject to all blocking checks.

Preparation first resolves and pins an external executable. If a simple literal name is absent from the host's PATH lookup, it is passed to the selected shell with `CommandKind: shell-command` and an empty `ResolvedExecutable`. Explicit or relative file paths never take this fallback. Resolved-target path matchers do not match shell commands; working-directory matchers still apply. Native resolution takes precedence even if the shell has a same-name builtin or alias.

Shell-command permission authorizes the literal name, not a verified implementation. Aliases are not expanded or canonicalized: configure each permitted spelling. Modules, aliases and shell lookup (including cwd/relative PATH where supported) can affect which implementation the shell selects. Literal shell commands can participate in sequences, conditionals, and pipelines. Each command name must pass policy before the shell starts. Allowed shell commands can change shell state, including the working directory. The policy directory is the initial request directory; it does not confine relative file access after such changes. This is deliberately a command-name filter, not immutable binding of builtins or protection from command shadowing. Use explicit external targets when file identity matters. Unknown names need matching ordinary permission or eligible uncovered-command approval; permitted but nonexistent names fail in the shell.

PowerShell receives the original argument text, including named parameters, `--`, and comma arrays such as `-Context 3,6`. The shell determines parameter binding and argument types. Quoted operators and commas remain quoted. There is no cmdlet-specific parameter parsing or binding. Named variable references and scalar assignments are supported as described below; command substitutions, script blocks, calculated command names, and module-qualified command names remain outside the admitted subset. CMD shell commands retain the admitted original argument text because builtins consume text rather than native argv; their policy filters still use the parsed, joined argument values.

### Variables and environment setup

Variable syntax is preserved for evaluation in the child shell:

- PowerShell/`pwsh`: `$name`, `${name}`, `$env:NAME`, and `${env:NAME}` in arguments, including double-quoted strings. Ordinary variable and environment assignments accept a quoted scalar, number, or another variable reference, for example `$env:GIT_AUTHOR_DATE = '2026-11-13T05:44:00-05:00'; git status`. Scoped ordinary variables are supported; provider assignments that define functions or aliases are not.
- Bash/sh/zsh: `$NAME` and `${NAME}` references, assignment statements such as `VALUE='text'; git status "$VALUE"`, and assignment prefixes such as `GIT_AUTHOR_DATE='2026-11-13T05:44:00-05:00' git status`. `export`, like any other builtin command, needs command permission or eligible uncovered-command approval.
- CMD: `%NAME%` references and `!NAME!` references when delayed expansion is enabled in the shell. `set` remains an ordinary policy-controlled builtin. CMD's expansion timing still applies; setting a variable and using `%NAME%` on the same command line does not imply that the new value is observed.

Setup statements are admitted as part of a request containing at least one authorized named command. They do not add executable actions or require a separate rule for assignment syntax. All named actions are checked before setup, redirection, or any command executes. Command heads and script operands must remain explicit; references cannot choose a different executable or script at runtime. Assignment from command output, `$()`/backtick command substitution, script blocks, and inline interpreter programs remain unsupported. This is shell setup for ordinary CLI work, not an additional custom-scripting path.

Assignment setup cannot set interpreter startup inputs (`BASH_ENV`, `ENV`, `ZDOTDIR`, `SHELLOPTS`, or `BASHOPTS`; reserved case-insensitively). This applies to POSIX assignment prefixes and standalone assignments, and PowerShell environment assignments, including setup before a later interpreter invocation. These inputs could introduce startup code or options outside the explicitly authorized command and script actions.

Variables are not evaluated by the host. Policy facts and argument-deny expressions see submitted references, not their expanded values; exact approvals bind the submitted syntax and frozen initial environment, not a predicted runtime value. Variable values can change arguments and shell behavior; CMD expansion can also introduce shell syntax. These text filters do not inspect resulting operations or provide a sandbox. Assignments affect only that child shell and its descendants, never the host process or later tool calls.

### Command groups, pipelines, and log files

Add this rule to `tools.runProcess.commandPolicy.platforms.windows.shells.pwsh.rules` to permit the `Select-*` command group in one checkout:

```json
{
  "id": "powershell-selection",
  "policy": "Allow",
  "matchers": [
    { "type": "glob", "fact": "ExecutableName", "value": "Select-*", "ignoreCase": true },
    { "type": "exact", "fact": "CommandKind", "value": "shell-command" },
    { "type": "path", "fact": "WorkingDirectory", "values": ["C:/source/repos/Threadsmith"] }
  ]
}
```

This covers `Select-String` and `Select-Object` without individual executable-list entries. Change the directory to your checkout. The group grants matching names; it does not prove that their implementation is read-only. Use another explicit rule for `gh`, such as an `executable` matcher with value `gh` and the same directory scope. If a suitable `gh` rule already exists, keep it.

With both rules allowed and `pwsh` in `tools.allowedExecutables`, these forms are supported:

```powershell
gh run view 43210252869 --repo Threadsmith-NET/Threadsmith.NET --job 131155719715 --log | Select-String -Pattern 'fail|error|Expected:|Actual:|Stack Trace:' -Context 3,6
gh run view --job 131155720059 --repo Threadsmith-NET/Threadsmith.NET --log > .threadsmith/.scratchpad/ci-linux.log
```

Use an existing output directory. `>` creates or overwrites the file; `>>` appends. A denied command anywhere in the request prevents the entire launch, including redirection. No separate command permission is required for `>`.

### Optional argument deny expressions

Arguments are allowed by the normal command policy unless an applicable rule's `denyArgumentsMatching` expression matches. Omitted or empty arrays add no argument restriction. Any match denies the whole tool invocation without approval, including when the rule's outcome is overridden. Only replacing or disabling the ordinary rule removes its expressions; user rules cannot remove machine-enforced restrictions.

Each expression searches `string.Join(' ', arguments)`: the shell parser's submitted argument values joined with single spaces, excluding the command name. Shell quoting is already removed, but variable references retain their source spelling and are not expanded. No lowercasing, path resolution, whitespace folding within values or program-specific interpretation occurs. Argument boundaries are not preserved: `"hello world"` and `hello world` produce the same text. Patterns can match inside quoted values or after `--`.

Search is case-sensitive by default. Use inline `(?i)` for case-insensitive matching and explicit anchors for whole-string restrictions. Up to 64 expressions per rule, each at most 4096 characters, use non-backtracking, culture-invariant regex with a 100 ms evaluation timeout. Invalid/unsupported patterns reject configuration; matching errors and timeouts deny execution.

For example, a complete replacement for the shipped Git rule in user `tools.runProcess.commandPolicy.common.rules` could be:

```json
{
  "id": "git-standard",
  "policy": "Allow",
  "matchers": [{ "type": "executable", "value": "git" }],
  "denyArgumentsMatching": ["(^| )--exec(?:=| |$)", "private/path"]
}
```

These are text filters, not filesystem protection or exhaustive detection of equivalent operations. This example replaces, rather than appends to, the shipped Git restrictions.

Shipped executable identities and argument deny expressions are in `src/Threadsmith.Policies/Defaults/command-policy.json` in the source repository. Machine/user records use the same schema: replace a complete same-ID ordinary rule to change its expressions or outcome, or disable it. Machine-enforced constraints and host shell-binding safety still apply.

Source-wide `common` is applied before platform-common and shell-specific records within each source; machine then user records still replace the baseline by ID. Source-wide profiles cannot contain shell maps.

## Defaults and limits

Shipped rules allow Git and .NET CLI commands without subcommand dispatch or option parsing. This includes extension dispatch and unknown options unless a deny expression matches. Build/test may use implicit restore. These Allows add no mandatory no-restore flags or command approval prompts.

Matching shipped denials for direct HTTP clients and OS component installation remain blocking. An action with no ordinary match can use the default uncovered-command approval flow only if all other checks pass. The shipped HTTP-client name set is case-insensitive on every platform, including explicit external paths; this deliberately also denies distinct uppercase Unix names in that set. The Git rule uses a small configurable set of deny expressions for selected explicit execution text. They do not detect every abbreviation, short-option cluster or equivalent form and can reject harmless lookalikes, including option-looking message text. They do not inspect ambient Git hooks/helpers/configuration or prohibit normal network and package workflows. Review or replace the expressions deliberately when changing trusted policy.

Preparation identifies explicit command names and checks every named action in a sequence or pipeline. External command heads and script paths retain their resolved binding. Argument text, variable setup, redirection, and shell separators are passed to the shell without argument reconstruction. This includes `>`, `>>`, and stream redirection such as `2>&1`; redirection targets are not command names or policy arguments. Named variable references are supported; argument policy remains source-based rather than matching expanded values. Embedded literal tildes, including unquoted .NET filters such as `FullyQualifiedName~ShellCommandPolicy`, are preserved; unsupported home-expansion forms remain rejected. PowerShell quoted executable names require an invocation operator. Profiles/startup hooks are disabled where supported and initial environment inputs are frozen; admitted setup can change the child environment. PowerShell's `--%` stop-parsing token is rejected even when quoted. Windows Bash/sh/zsh launches initially set `MSYS2_ARG_CONV_EXCL=*` and `MSYS_NO_PATHCONV=1`. Calculated command/script names, command substitution, inline script syntax, unanalyzed nested shell dialects, and here-documents remain unsupported. Unquoted glob and expansion metacharacters are rejected before authorization with denial feedback naming the character; quoting the argument passes it literally. Redirection uses the account permissions of the shell; it does not inherit `write_file` folder grants. Literal evaluation or dispatch commands, like other commands, need command permission or eligible uncovered-command approval; their downstream behavior is not inspected. The current limits are 32,768 command characters, bounded static actions/tokens, 512 KiB policy documents, JSON depth 32, matcher nesting 12 and bounded live grant stores.

Windows native `cmd`, Windows PowerShell, `pwsh`, native Git Bash and `sh` have local shadowing fixture evidence. `zsh` was unavailable locally. WSL `bash.exe` wrappers are rejected because they cannot bind Windows native target identities. Linux/macOS and unavailable dialects still require their own real-platform evidence before support is claimed. Parser/fake-process tests are not that evidence.

Approved programs retain ambient authority and may execute arbitrary build/test/plugin code or access the network. Absolute paths do not eliminate file-replacement races.

## Local inspection, revocation and reload

These are manual interactive commands, not model tools:

- `/command-policy <shell> inspect`: bounded counts, fingerprint, revision, and identity previews for effective rules, sources, persistent approvals and live grants. Each category shows at most eight entries, with each entry limited to 120 characters. Matcher payloads are not rendered. Inspect machine/user configuration files for full persistent definitions.
- `/command-policy <shell> reset-session`: revoke all live command approvals, leaving persistent approvals unchanged.
- `/command-policy <shell> revoke <id>`: remove an exact saved user approval through the shared configuration service and activate the result.
- `/command-policy <shell> reload`: validate manually edited sources without rewriting them. This explicit manual operation reuses the existing full repository rebind and requires idle execution. Invalid reload leaves authority unavailable; correct the file and reload again. No stale authority snapshot is retained for recovery. Always saves use the focused command-policy refresh and do not rebind an active repository.

Edit machine/user rule definitions deliberately, then reload. There is no automatic conversion of old executable lists or automatic rewriting of user configuration. Other settings are preserved by coordinated updates. Before publication, managed updates validate the exact saved policy representation and enclosing trusted-file size against startup limits. An oversized or otherwise invalid candidate leaves the file and valid current authority unchanged. A receipt distinguishes disk publication from activation; never assume a saved-but-inactive update authorized execution.

## Acceptance/manual cases

Stable case IDs for this feature:

- **SC106-01**: valid uncovered input uses `ApprovalRequiredSession` by default, with Once/Session/Deny and no Always or persistent writes. With the fallback disabled, it denies without a prompt or launcher call. Machine outer enforced false locks it off; enforced true cannot widen trusted false. Forbidden configuration sources cannot set it. Headless execution without a handler denies. Explicit denials, conflicts, argument denials, errors, unsupported grammar, and missing closed-set membership remain blocking.
- **SC106-02**: every outcome offers exactly its permitted choices; unknown/forged/replayed choices fail.
- **SC106-03**: a denied stage prevents the whole compound request from starting.
- **SC106-04**: a same-name cwd native executable never shadows the authorized absolute PATH target. Include `cmd` + `git status`; run a no-shadow positive control and record actual shell version/startup/environment.
- **SC106-05**: Once cannot replay, reset invalidates queued remembered admission, session transitions clear live grants, and saved approval revocation survives restart.
- **SC106-06**: revision conflict, cancellation, linked destination, failed save and failed activation never silently publish authority or drop unrelated settings.
- **SC106-07**: parent/child/headless invocation retains normal trust, tool, hooks, activity, budget and cancellation gates; model-visible surfaces contain no rule catalogs/grants or workaround advice.

Use harmless fixture executables, synthetic hosts and secret canaries. Do not fetch public pages or install components to prove denial. Synchronize on observable completion and test-runner cancellation, not sleeps or runner-speed deadlines.
