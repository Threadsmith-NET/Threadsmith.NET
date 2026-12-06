# Threadsmith.NET Manual Test Plan

## MTP-EXIT-RESUME — Relaunch the active session after shutdown

Use disposable repositories and non-secret messages. Record OS, terminal, shell, launcher (apphost or `dotnet` DLL), and actual commands/results. Mark unavailable platforms unverified.

1. Start the TUI, exchange a message, and enter `/quit`. Confirm terminal cleanup restores the normal screen, cursor, input and mouse modes before one copyable resume command appears. Run it in PowerShell on Windows or a POSIX shell on macOS/Linux. Confirm the same session and recent saved messages are restored before the composer appears, with normal trust/solution startup and compatible saved model/reasoning selection preserved even when repository defaults differ.
2. Repeat using Ctrl+C at an idle composer, during model/tool work, and after session activation during startup. Verify shutdown cancels and joins work, and prints the command after cleanup. Cancelling before activation prints no command. Forced process termination and closing the terminal are not guaranteed to print anything.
3. Use `/new`, `/resume <other-id>`, and `/clone` before exiting. Confirm each command targets the session active at exit, not the initial session or clone source. Start in repository A, use `/open` to switch to B, and repeat `/quit` and Ctrl+C; relaunch must target B's session while retaining the original absolute database and artifact locations. Repeat with custom persistence-path/artifact-directory overrides and a saved message large enough to use artifact storage.
4. Exercise apphost and `dotnet <application.dll>` launchers, paths with spaces, ASCII and typographic apostrophes (U+2018, U+2019, U+201A, U+201B), shell metacharacters such as `;` and `#`, and explicit solution selection. In PowerShell, first inspect the command with its parser only (do not execute adversarial text): verify one command with literal arguments that exactly match the original paths, including adjacent mixed quote characters. Copy the complete command for ordinary-path relaunch; verify literal argument handling, no arbitrary original overrides or secrets, and no automatic trust escalation. Missing, malformed, duplicate, unavailable and cross-repository `--resume` IDs must fail visibly; invalid CLI combinations must fail before startup side effects. Headless commands must not gain a shutdown banner.


## MTP-GOAL-01 — Stop, continue, and cancel a session goal

Use disposable sessions, a disposable repository/database, and non-secret messages. For repeatable replies, use a scripted provider that supports normal text finishes, records requests, and can hold a work response or a continuation check open with explicit barriers. Retain the database/artifacts across restart; record session IDs, terminal, OS, provider, launcher, actual commands/results, and unavailable environments. Synchronize on observable requests/completion, not sleeps or wall-clock deadlines. Keep ordinary safeguards enabled.

1. Enter `/goal set "Write a two-sentence greeting"`. Have the worker return the greeting followed by the standalone sentence `All requested work is complete.`. Confirm the answer appears once, the run ends, and `/goal` shows no active goal. There should be one work request.
2. Set the goal again. Return the first sentence followed by `Requested work remains.`. Confirm MAIN shows a continuation notice and the next work request arrives without user input. Finish the greeting and report completion.
3. Repeat with a free-form reply such as “I still have the second sentence to write.” Hold the tool-free status request open and observe `Checking continuation`. Return `CONTINUE` and finish the greeting on the next round. Repeat with “I finished the greeting.” and return `STOP`. Confirm the goal clears with the worker's answer as the final output.
4. Stop a work round and use `/goal` to verify the goal remains active. Submit `continue` to resume. During a held status check, pause and enter `/goal cancel`. Release the old check and verify it cannot restart that goal.
5. Set `execution:maxGoalContinuations` to `2` before startup. Have the worker close each reply with `Requested work remains.`. Expect the initial work round and two automatic continuations, then a pause with the goal still active. Submit `continue` to resume.
6. Set the trusted ceiling to `0` and a positive value in repository configuration. Restart and submit a goal whose first reply says `Requested work remains.`. Expect the goal to pause after the first reply, with no second work round until you submit `continue`.
7. Pause during a held status check and enter `/goal set "Write a one-sentence farewell"` at `steer >`. Confirm the same run resumes without another input and its next work request carries the farewell goal instead of the greeting goal.
8. Set a goal, wait until the scripted provider observes work, then terminate the disposable application process while its reply is held. Relaunch against the same repository/database/artifacts and enter `/resume <session-id>`. Confirm restoration precedes one automatic ordinary submission, `Continuing restored goal.` appears, and work begins without entering `continue` or another message. Inspect the captured request for the saved goal and retained history; previously completed tool effects must not be blindly replayed. Repeat from a separately interrupted goal using startup `--tui --resume <session-id>` with the same storage overrides and no composer input. If a launcher cannot be exercised, mark it unverified.
9. Have a goal reply require your answer and return `WAIT` from the continuation check; repeat with an unclassifiable check response. Confirm the run pauses and `/goal` still shows the goal. Restart and resume through each entry point; the goal is restored and automatically attempted once. If the worker still needs your answer, it must ask through the normal input path, not invent an answer or repeatedly retry in the interaction loop.
10. With controlled disposable fixtures, reject automatic submission at admission, fail the resumed provider, and cancel a held resumed run. Confirm the unfinished goal remains saved, normal error/cancellation presentation returns to the composer, and no automatic interaction-level retry occurs. Verify ordinary trust/readiness, model, recovery, approval, budget, and cancellation checks remain in force; a restored goal grants no approval.
11. Complete a goal, restart, and resume through each entry point. Confirm `/goal` is empty and no automatic goal request occurs. Repeat after explicit `/goal cancel`. Replace a goal before interruption and confirm only the replacement returns. In a controlled storage-failure fixture, fail the completion/cancellation write; confirm the failure is visible and the accepted goal remains open. Release an obsolete status check after replacement and verify it cannot clear the replacement or resurrect a cleared goal.
12. Clone a session that has a pending goal. Confirm the clone has no goal and no automatic goal request, while the source retains its goal. Resume a no-goal session and a read-only/legacy fixture; neither automatically starts work. Record forced-process restart results separately from fresh-component automated tests and do not infer Linux/macOS or installed-terminal success from another platform.

## MTP-MODAL-WRAP — Modal text reflow

**Prerequisites:** Use non-secret fixtures with long prose, unbroken paths, explicit newlines, CJK and combining characters. Record OS, terminal/version and theme.

1. Open Extensions, Skills and MCP and select entries with long details. Narrow and widen the terminal while each remains selected. Confirm the inline detail preview uses at most three physical rows, with no text painted over the tree. Short details remain complete; longer details show an `… F2 details` hint. Use F2 to open the dedicated scrollable details view and Home/End/PgUp/PgDn to reach the full text. Escape or F2 returns to the same selection and filter without closing the settings dialog. Space, F3 and paste in details must not toggle settings, run actions or change the filter. Change selection and confirm the prior preview disappears. Repeat at 40×12 and after enabling or verifying an item.
2. Repeat resize and long-text checks in choice/approval and source viewers, keyboard and command help, the command palette, clarification questions, memory browsing/editing, context usage and tool statistics. Confirm headings, hints, descriptions, errors and options wrap; scroll/page movement and selected-item reveal use the remaining visible area. Existing full-detail views remain available for content taller than the screen; statistics tables retain horizontal column scrolling.
3. Check 160×50, 80×24 and 40×12, then below minimum and back. Confirm the Skills tree widens for longer labels, up to 120 columns, keeping a skill on one line when it fits; narrower terminals still wrap without losing text. Confirm no body/footer overlap, stale text, selection loss or unintended action. Where the screen cannot hold all fixed controls, verify existing compact/enlarge/details guidance rather than an overlapping editor. Test mouse tabs, editor clicks, source selection/copy and table scrolling after reflow. Repeat with NO_COLOR.
4. With a theme whose dialog background is not terminal-default black, open Skills, Extensions, MCP and the command palette with fewer items than visible rows. Confirm unused list rows match the dialog background, ordinary rows retain theme colors, and the selected row remains highlighted across every wrapped continuation. Move selection, filter to no matches, clear the filter and resize; confirm no black rectangles or stale highlights appear.
5. At 40×12, paste a 256-character choice filter and clear it with Backspace without resizing. Select `/mcp` in the command palette and confirm the highlighted result remains visible above its details. Open context usage and confirm the input token count and enlarge/close guidance remain visible. At 40×16, select Other in a multi-question clarification, enter a draft, then Shift+Tab to choices; confirm the focused choice is visible and the draft survives. In the memory editor, click blank space to the right of Save and Cancel; neither click may save or close the draft, while clicking each label still works. Check a long locked MCP profile with no explicit group path; its label tail must remain visible after wrapping.
6. During startup, use a long operation label and diagnostic. Confirm labels wrap rather than ending in an ellipsis, active work and timers retain priority over completed history, and fatal overflow still discloses the full diagnostic on exit. Record physical Windows/Linux/macOS results separately from automated rendering checks; mark unavailable environments unverified.

## Memory-add reconciliation display

In a disposable repository, have the model propose a non-sensitive multiline memory that requires reconciliation with an existing note. Confirm the completed `memories` tool block retains its ordinary `TOOLS:` header (name, status and elapsed time), with no expander or memory count on that line. The following bracketed detail line starts collapsed with `[+]`, the candidate count and a not-added reconciliation status, matching the C# script layout. Expand it to show only the host reconciliation notice (not added) and the proposed memory text, all inside the normal `│`/`└` tool-output brackets. Existing candidate notes, IDs, reconciliation instructions, and diagnostic fields must not be printed. Check both situational and standing-preference proposals, long notes, blank lines, and terminal-control text. Confirm controls remain escaped and configured display truncation stays visible. The model must still receive the full reconciliation response and be able to update a matching note or confirm a distinct proposal. Record physical-terminal and OS checks separately from automated transcript tests.

For automatic situational/intelligence recall and successful `repository_intelligence` or `memories` results, confirm the default display shows only a memory count/status with `[+]`, not note text or supporting paths. For tool results, verify the unchanged `TOOLS:` header is followed immediately by the bracketed count/expander line. For automatic recall, test situational-only, intelligence-only and mixed recalls: verify a `MEMORIES: automatic recall - completed` header followed immediately by the same indented bracketed count/expander line, never a bare left-aligned expander. Automatic recall must not invent a tool invocation or elapsed time, and its added interactive header must not change redirected output. Clicking either header must not expand details. Expand with mouse and with Ctrl+Up/Down then Enter/Space; verify the existing full output appears, including supporting paths and omissions, and collapses again. Repeat in MAIN and child-agent output, resize while expanded, and verify redirected output still contains the full details. Ordinary standing preferences remain suppressed in automatic recall; intelligence-owned preferences follow the intelligence display. Memory-tool preference results retain their existing detail filtering. Failed tools and investigation checklist output retain their existing visible notices. Domain-level query errors, disabled/uncollected intelligence and incomplete results must also leave their outcome and resolution visible without expansion, even when the tool header says completed. Near byte/line retention limits, a fitting expanded memory block must remain expandable without counting its preserved tool header twice. Record unavailable physical-terminal/OS checks explicitly.

## MT-SCRIPT-SOURCE-01 — Script preview and exact copy

**Prerequisites:** Use a disposable fully trusted repository with the existing scratchpad and `csharp_script` tool explicitly enabled. Use non-secret fixtures. Record OS, terminal/version, clipboard support, and configured retention/copy limits. Do not broaden permissions to test the viewer.

1. Submit two distinct snippets, one as an eligible child tool call. Include a compilation failure and a runtime failure. Confirm output and errors remain visible and each **C# script** preview starts collapsed inside its own `TOOLS: csharp_script` block, with no blank row or `no additional detail` line before the controls when there is no result detail.
2. Expand by mouse and by output focus with Ctrl+Up/Down then Enter/Space. In both states, only the **[+] / [-] C# script execution** label should be underlined when focused and respond to clicks. Click the indent, bracket, and empty space to the right to verify none toggles the preview. Narrow the terminal until the label wraps and verify its visible text is still clickable. Test 20 and 21 lines, CRLF/LF/CR, blank lines, and one line above 8,192 characters with a surrogate pair at the boundary. Confirm the preview uses the semantic-feedback-style `│` detail lines, preserves indentation and blank lines, and has no syntax highlighting. Confirm bounded preview and visible truncation within those detail lines. The **View full script…** link must be on its own closing `└` line below the preview. Collapse it and activate the still-visible bracketed link without reopening the preview; the existing modal, syntax highlighting, and copy behavior must remain unchanged.
3. Open source above 1,024 lines, including a maximum-size snippet of short nonempty lines. Above 256 logical lines, confirm readable plain styling and unchanged copy behavior. With transcript chunk sizes 1 and 2, open maximum-size tab-heavy source and confirm both the beginning and end remain reachable and F6 copies the selected original range. Scroll with arrows, PgUp/PgDn, Home/End, and the mouse wheel to its final text. Confirm the heading and footer stay fixed and long lines wrap within the viewport. Resize wide, narrow, below modal minimum, then wide. Select by mouse and Shift+arrows. Use F6 for selection and F4 for full source. Paste into a safe byte-aware comparison tool and compare with the original input, including tabs, spaces, Unicode, and mixed/trailing line endings. Source is read-only; opening it starts no process or source-file read.
4. Test ASCII at the clipboard byte limit, multibyte text within it, and multibyte text above it. Confirm complete exact copy within policy and a visible failure above it, with no partial full-copy success. Test a terminal with OSC 52 disabled; distinguish a sent sequence from terminal clipboard acceptance. Confirm terminal-control/markup-like source cannot alter terminal state or define actions.
5. Keep a draft and output focus before opening, then close with Escape. Confirm focus and draft survive, later keys reach the underlying view, and the correct invocation opens from MAIN and child output. Repeat while model/tool work continues. Compare the source viewer with Skills: confirm the shared frame styling, heading immediately below the border, blank row, muted subtitle, and fixed status/footer rows. Confirm one blank row separates the subtitle from the source. At the minimum terminal size, confirm source remains visible above the footer. Use a theme with different Default and OutputStreamPaneRole backgrounds; confirm the frame and padding retain the standard modal background while the entire code viewport (text, token spans, spaces, blank lines, and unused area) uses OutputStreamPaneRole, including after resize and scrolling. In Markdown Friendly Dark, the code viewport is black. Syntax foregrounds remain highlighted. Inspect theme/NO_COLOR and failed/unsupported highlighting for readable text.
6. Test a 256-byte transcript with tab-heavy source, and a five-line transcript with a 20-line source. Expand, collapse, and resize. Confirm the result and full-source control remain, and the header reports the omitted preview (or uses **[!] C# script** when even the notice cannot fit). Append a diagnostic after a collapsed script, then use the retained-byte limit to evict the script block but not the diagnostic. Confirm the newer diagnostic stays visible without a resize. Exhaust configured retention, close a completed child, switch sessions, then restore an older session. Confirm no stale source action or file-path substitution. Inspect model responses, event serialization, logs, and headless output for newly copied source. Record real-terminal results separately from automated coverage and mark unavailable platforms unverified.

## MTP-SC106 — Shell policy, exact approvals and native binding

**Prerequisites:** Use disposable trusted configuration/repositories, backups, inert executable markers, controlled approval/publication barriers and a recording launch boundary. Keep generic host restrictions enabled. Never fetch public pages or install components merely to prove denial. Use the command-policy operations reference for the current schema and local management commands.

1. Exercise SC106-01/02. Verify unmatched actions deny silently, all five outcomes offer only their permitted scopes, and mandatory generic review is not bypassed. Test ordinary Git/.NET workflows, implicit restore and remote/package/tool/workload arguments. Verify omitted/empty deny expressions add no argument restriction. Add expressions and verify any match denies, including text inside a quoted value and a denied pipeline stage. Check joined literal values, search versus anchors, default case sensitivity, inline `(?i)`, preserved whitespace within values and invalid-pattern rejection. Use fixture executables to avoid live side effects.
2. Exercise SC106-03. Put a denied action first, middle and last in safe supported compounds. Check the recording launcher and normal activity/completion, not only displayed denial text. Compare manual/model/eligible-child/headless paths and cancellation.
3. Exercise SC106-04 on each available Windows/Linux/macOS shell pair. Run the no-shadow control and cwd-shadow fixture, including cmd `git status` versus repository-local `git.exe`. Record exact executable identities, arguments, directory, startup inputs and shell versions. Exercise controlled PATH/PATHEXT changes and unsupported syntax. Repeat with the reported PowerShell Git date assignments using an inert Git stand-in, POSIX assignment prefixes, and CMD environment references. Verify actual expanded argv, source-based argument denial, unchanged approval, and no setup or other side effects when a later named command is denied. Variables remain local to the child shell; command substitutions, script blocks, and inline interpreter programs remain rejected. Do not mark unavailable pairs validated.
4. Exercise SC106-05 with Once, Session and Always. Use explicit barriers before the response, during save and after commit. Run reset-session and an unrelated authority refresh; no stale continuation may launch. A committed persistent approval is not undone by live reset. Inspect it, explicitly revoke it, reload and restart. Test pending/queued cancellation and same-session resume without inherited live grants.
5. Exercise SC106-06 with BOM input, revision conflict, malformed/null policy, malformed parent objects, prohibited source, linked destination, save failure and activation failure. Verify unrelated configuration survives and unavailable authority stays blocked. Distinguish saved bytes from activated permission.
6. Exercise SC106-07 with harmless canaries. Inspect user-only management/modal details, model requests/results, events/logs, restored context and retrieved evidence. Verify no policy internals or bypass suggestions reach the model.
7. Exercise SC106-02 with non-file commands: PowerShell `Write-Output -InputObject 'fixture-value'`, CMD `echo fixture-value` and POSIX `pwd`, using a controlled empty PATH and the normal process path. Apply all outcomes and an argument-deny expression; a denied later pipeline stage must prevent all execution. Check PowerShell named parameters and quoted parameter-looking values. Verify the approval labels a shell command rather than a file. Configure each alias spelling separately. Shell-name permission does not pin an implementation or exclude cwd/module/alias lookup.
8. Inspect a large policy with `/command-policy <shell> inspect`: verify counts, fingerprint, revision, at most eight bounded identity previews per category and omission counts, with no matcher payload dump. Attempt a managed update whose final indented policy crosses the document limit; verify unchanged disk content and current authority. Compile mixed Windows/Unix platform roots on each host. Submit an unquoted .NET `FullyQualifiedName~ShellCommandPolicy` filter and compare native argv; verify a configured argument denial still applies. Compare PowerShell `one,two` arrays with quoted comma literals and native comma arguments. Check a permitted cmdlet pipeline and file redirection. Verify a denied later stage prevents all commands and file creation.
9. Record platform, terminal, shell/version, actual commands, outcome, fixture evidence and omitted areas. Record physical-terminal/modal behavior separately from automated tests. Synchronize on operation completion or barriers, never sleeps or runner-speed deadlines.

**Expected:** One host-owned execution/publication path, exact revocable approval and honest evidence/limits. Approved programs retain ambient authority; this is not an OS/network sandbox.

## MTP-COMMAND-POLICY-AUTHOR — Guided command policy authoring

**Prerequisites:** Use disposable trusted repositories and configuration fixtures, an enabled maintained command-policy-authoring skill, and a controlled or configured model. Keep copies of machine and user configuration. Use inert executables and scripts and recording launch/publication boundaries. Record OS, terminal, model, and available shells. Do not run command examples to validate authoring.

1. Find the validator under Native Skill Tools. Keep it and `ask_user` normally disabled. Invoke the maintained skill through `/skills use`, ordinary model invocation, and the headless adapter. Verify required-tool availability inside the skill only. Test explicit denials, restrictive allowlists, disabled packages, and child restrictions; none may be bypassed.
2. Supply only a request, then answer necessary questions through the existing question controls. Test ambiguous approval intent, declined answers, and an unavailable question surface. Omit `workingDirectory`; verify the active repository root is used, even if the process directory differs. It must not silently become a policy directory matcher.
3. Include a native command, literal builtin or alias, script, sequence, and pipeline. Test supported setup and references, unsupported syntax, and unknown targets. Inspect every prepared action and separate script/interpreter outcomes. Verify zero launches.
4. Exercise all five outcomes, explicit versus default denial, malformed/duplicate/unknown JSON, rule conflicts, overrides, and argument restrictions. Correct a failed draft, make a user clarification, and check again within one execution. Retain agreed examples and requirements; do not accept weaker expectations merely to pass.
5. Test machine and user candidates against an empty baseline. Inspect broad matcher warnings, optional supplied outer-executable checks, candidate digest, example identity, and final exact JSON. Modify a candidate or examples and verify a new check is required. Test unsupported requirements, user stop, cancellation, and budget exhaustion without false validation claims.
6. Review manual merge instructions: `tools` hierarchy, schema version, rule-ID replacement, explicit overrides, array replacement, separately listed executable additions, reload/restart guidance, and documented configuration locations. Preserve unrelated settings. The skill must not inspect or edit active configuration.
7. Cancel at an explicit tool barrier and change repository/session ownership. Verify discarded late results and normal activity completion. Resume using current package, policy, registrations, and budgets, not checkpoint authority. Verify outer settings and concurrent executions remain unchanged.
8. Put harmless canaries in active policy sources. Inspect tool results, skill context, logs, events, and restored output for leaks. Supplied drafts and examples are normal model inputs; active policy must remain absent. Verify zero configuration writes, activation calls, and persistent grants.
9. Enable the validator normally and invoke it directly through the same pipeline. Verify existing `/command-policy` management remains unchanged. Repeat on each available OS/shell pair and record missing pairs and terminal limits separately. Use observable completion, not sleeps.

**Expected:** The existing native skill and tool paths produce an isolated checked proposal or an honest incomplete result through collaboration. They execute no command examples, write no configuration, and grant no authority.

## Startup status columns

Start interactively with a solution/project name of 25 characters, then a longer name. Verify startup rows use a 6-character elapsed-seconds column (including the trailing `s`), a 42-cell item column, and a 9-character status column, with one space between columns. Running, completed, failed, retained, semantic, and decorative rows must align. Only overlong items show `...`, replacing the last three available cells. Resize to 40×12 and back; the item column may shorten to keep status visible. Confirm diagnostic details and fatal acknowledgment remain readable. Record physical terminal/platform checks separately from automated projection tests.

## MTP-TOOL-STATS — Repository counts, durations and reset

**Prerequisites:** Use disposable repositories and a backed-up database. Enable a safe built-in tool and representative extension/MCP tools with their ordinary policy and consent. Do not reset statistics that must be retained.

1. Complete a successful tool request and a terminal policy/approval denial or execution failure. Enter `/toolstats`; verify counts, UTC completion, duration fields and measured-count coverage. Inspect zero and unavailable measurements without treating them as equal.
2. Verify a blank line separates “Stored tools, including unavailable tools…” from the DataTable header, with no bottom details pane or Tab list/details switch. Verify all nine columns: Tool ID, Total, Success, Failure, Total duration, Average duration, Last-run duration, Measured invocations, and Last invocation (UTC). Check the final timestamp column displays UTC through whole seconds, without fractional seconds. Check average durations round to the nearest whole millisecond, with midpoint values rounded up (200.5 ms becomes 201 ms), while zero and unavailable remain distinct. Keep the existing stored-row order. Navigate many rows using Up/Down, Page Up/Down and Home/End; use Left/Right to reach all columns. With mouse capture enabled, use the horizontal wheel to scroll columns and the vertical wheel over the table to navigate rows. Resize to 40×12, 40×13, 40×14 and back; full fields must remain reachable. Include a long Unicode tool ID. Check every header label uses the main TUI output-pane background while retaining Status-role text styling. Use a theme where Default and SelectionPrompt backgrounds differ from OutputStreamPaneRole (including a non-black output pane); the header labels must match the output pane, not the selected row. Check the header, selected and ordinary rows with custom themes and `NO_COLOR`; no package-default cyan should override the host styles. Verify R reset, F5 refresh with selected-tool preservation, Escape close and F12 mouse-capture toggle still work.
3. Disconnect/unload a tool. Restart normally and verify its stored row remains. Inspect another repository; it must not show the first repository's rows. Repeat with a custom initial `persistence:path`.
4. Press R to reset all statistics. Verify committed refresh. Complete another invocation and verify its new row. Repeat with `/toolstats reset`; it must have the same deletion/refresh behavior.
5. Hold storage work in a controlled test environment. Verify tools complete without waiting. During pending initial loading or reset, press Escape; the composer draft/focus must return. An admitted reset may still commit; reopen to check, not to assume rollback.
6. Interrupt a clarification and complete another. Verify one terminal count per question and no human-wait contribution to measured duration. Batch preflight alone and restored history must not add counts.
7. In a disposable controlled storage-failure fixture, exhaust persistence retries. Verify the red fixed lower-right message `Tool statistics persistence failure: disabled` appears without adding transcript text, changing output height, scrolling output, submitting the draft, or moving focus. Continue ordinary tool calls and switch MAIN/child views. Resize wide → 40×12 → below minimum → wide; verify bounded clipping, restoration, and no right-edge scroll artifact. Repeat with footer disabled, custom themes, and `NO_COLOR` (warning text without color). Statistics remain disabled until restart; reads and resets must report unavailable. Record physical-terminal/platform results separately.

**Expected:** Repository-owned counts and measurements survive normal shutdown; reset and snapshots follow queue order. Storage faults report unavailable accounting, not successful reset or exact partial totals. Abrupt process exit can lose queued entries; do not claim crash-durable admission. Record operating system, terminal, adapters and any unexercised checks.

## MTP-AGENT-TABS — Finished subagent tabs

Keep completed, cancelled, discarded, and failed child tabs after a run. Submit a new conversation turn. Confirm that the completed, cancelled, and discarded tabs close, while failed tabs stay open. Confirm that queued or running children stay open if present. Repeat with a selected completed tab and confirm selection returns to MAIN. Use local commands, active-run steering, and an automatic intelligence refresh; confirm none clears stopped tabs. Confirm session history and child results remain available.

Launch more children while older active and stopped tabs remain open. Confirm MAIN stays first, the newest child appears directly to its right, and older tabs move toward right-side overflow without changing selection. Navigate the overflow and confirm that old stopped tabs remain inspectable until closed or evicted in oldest-first order.

1. Keep an unsent draft in MAIN and run two controlled child agents. Complete one child. Confirm its retained tab displays `[stopped]` and a small `x`; MAIN and the running child have no close control.
2. Click `x` on the unselected finished tab. Confirm the selection and draft stay intact. Repeat with a selected finished tab; confirm selection returns to MAIN, its exact draft remains available, and the running child continues.
3. Repeat with failed and cancelled children, long Unicode names, tab overflow, and terminal resizing down to 40×12. Confirm the visible `x` closes the matching tab, modal dialogs block background clicks, and closed tabs stay closed while MAIN continues. Record physical Windows and Unix checks separately from automated results.

4. Complete a controlled child immediately after its final usage observation, without a workspace refresh. Inspect its stopped header and F2 details. Confirm final model, provider, reasoning, context, and usage remain available, including after an authoritative status correction.
5. Supply non-sensitive instruction content above 65,536 UTF-16 characters. Confirm the first transcript block retains a sanitized prefix and shows an explicit instruction-retention notice before child output. Confirm the controlled provider receives the complete request. Repeat with failure before request preparation, concurrent children, and session restoration.

## Source-edit completion diagnostic separation

In a disposable repository, complete a source-edit run with incomplete final advisory coverage (for example, omitted earlier-project coverage). Confirm a `Source-edit validation incomplete` notice starts on a new line with a blank line before it, even when the final model answer has no trailing newline. Confirm the notice uses separate reason, compiler, analyzer, source-change, and build/test lines rather than an internal diagnostic code and a paragraph of repeated caveats. Force a controlled analyzer exception and confirm its sanitized cause is shown in the notice and analyzer details; with older evidence lacking a cause, confirm it explicitly says no specific reason was captured. Confirm the diagnostic remains visible once, applied edits remain on disk, and the run still reports incomplete validation. Record terminal/platform checks separately from automated projection tests.

## Stale repository model selection recovery

In a disposable repository, select a model with `/models`, exit, then remove or disable that profile while retaining another enabled model. Start with `--tui`; confirm output warns that the selected repository model was invalid and names the first enabled model in `/models` order as the replacement. Confirm ordinary requests use that replacement without requiring repair. Select a different model with `/models` and restart to verify persistence. Repeat with a mismatched provider/profile, partial selection, and opening another repository. Headless output must also report the warning and selected model. Record Windows/Linux/macOS terminal checks separately.


## MTP-279 — Multimodal input and image export

**Prerequisites:** Disposable repository containing non-sensitive PNG/JPEG fixtures with visually distinguishable contents, misleading extensions, an unsupported binary file, and prohibited-path fixtures. Configure a text-only profile and verified image-input profiles for each available provider. Use an output-capable endpoint or the deterministic generated-image fixture. Have a writable `write_file` allowed folder, clipboard-capable terminal, and recorded effective limits.

1. Ask the agent to find an image by filename/description and explain a visible detail. Confirm ordinary exploration and `read_file` activity, correlated image evidence, and actual image-bearing request admission. Repeat with an explicit path, text input, prohibited path, unsupported binary and oversized image.
2. Paste PNG/JPEG clipboard content using Ctrl+Alt+V, testing both legacy and enhanced keyboard reporting. Keep terminal settings unchanged. Also test F9 → Paste image from clipboard. Ctrl+V, Shift+Insert and terminal bracketed paste must remain text-only even when an image is available; empty terminal paste must not attach an image. During capture/import, confirm "Attaching image ..." appears in the attachment output. Press Ctrl+Alt+V repeatedly while a large image is importing; only one attachment should result. After success, capture failure, empty clipboard and admission failure, retry and confirm pasting works again. Check attachment metadata, removal, image-only and mixed submission. Change clipboard contents after capture; the submitted image must remain the captured one. Cancel capture, change composer/session, and exercise text-only secondary prompts; stale results must not attach elsewhere. Verify normal text paste still works. Paste an image and enter `/quit`; confirm immediate exit without an attachment-removal error or model request. Repeat with a preserved failed image submission, and confirm unsubmitted attachment references are released during shutdown.
3. Change to a text-only model before submission, exceed count/byte/context limits, and simulate clipboard unavailability. Confirm actionable errors and preserved draft/attachments. Retry with a capable model. Inspect context admission and cache behavior when only the image changes.
4. Repeat input through OpenAI-compatible, Codex OAuth and Anthropic profiles on their actual supported endpoints. Resume and clone a session; verify artifact access and explicit unavailable-content handling. Exercise a child with narrower content capabilities and confirm no unauthorized parent/sibling attachment access.
5. Obtain a generated image and ask the model to save its artifact with `write_file`. Compare file digest and bytes to the source artifact; inspect normal tool activity. Repeat with an existing destination, denied destination, malformed/truncated generation, cancellation and retry. Only a completed authorized write may report success. Verify image-input-only profiles do not claim image generation.
6. Inspect ordinary logs/transcripts for accidental binary/base64 payloads. Exercise retention while a draft and active request retain the same image. Confirm no premature deletion and no unbounded candidate-image preload. Record platform, terminal, provider/profile, configured limits, measured resource behavior and unsupported cases.

7. Complete a turn containing eight small images, then submit one new image. Confirm success with the oldest historical pixels omitted explicitly, while historical text/artifact IDs and the new attachment remain. Repeat by asking for an image/PDF tool read after the eight-image turn, including native replay and a memory refresh. Exercise the 20 MiB aggregate boundary with individually valid larger images. Submit eight current images and request another image read; confirm the run continues with current attachments intact and an explicit omission receipt for tool pixels. Repeat with seven current images and a two-page PDF, native replay, and multiple results sharing the remaining capacity. Have a child read an image, compact the exchange, then recover it through read_agent_evidence; admitted pixels remain available.

8. In disposable storage, set `persistence:maximumRetainedImageBytes` low enough to fit one fixture but not two distinct ones. Disable retention, paste/remove/repeat and confirm capacity recovers; retain a shared/archive reference and confirm it stays readable. Request a PDF page group exceeding the quota, then retry a single page; failure must not leak invisible page ownership. Raise the budget and retry. Raise `tools:readFile:pdfRenderDpi` and `tools:readFile:pdfRenderMaxDimension`, read a dense PDF and inspect increased page dimensions within 8192 pixels/edge and 16,777,216 pixels/page. Zero/negative values or an edge limit above 8192 must fail configuration validation.

**Expected:** Real image content reaches supported models through the existing execution path; clipboard failures preserve user work; binary output exports exact bytes under existing file authority. No silent omission, duplicate publication, raw payload logging or false output-capability claim.

**Limitations:** Terminal text paste does not transport arbitrary clipboard images; remote/SSH or missing platform helpers may prevent image capture. Input capability does not establish native output support. Deterministic output proves host/export behavior only; record missing credentials, unsupported endpoints and unassessed platform behavior explicitly.

Read a multipage PDF with text, diagrams and a scanned page using an Image-capable model. Check the first-page default, explicit `startPage`/`maximumPages`, next-page continuation, original byte count in completed output, and preservation on replay. Repeat with malformed/password-protected PDFs, out-of-range pages and text-only model selection; failures must be visible without false successful reads. Confirm native renderer loading on each release platform actually available and record unavailable platforms separately.

## MTP-275 — Progressive semantic readiness on a large solution

**Prerequisites:** A disposable trusted multi-project repository, an available .NET SDK, interactive and headless surfaces, a reproducible broken project, and a controlled provider for fixed requests. Save source changes before editing during preparation.

1. Open a representative trusted multi-project solution interactively. Record selection-to-composer time and initial confidence. Confirm the composer opens at usable `PartialCompilation` and exactly one initial load completion is observed.
2. Observe warming to full or honest degraded terminal coverage. Confirm confidence/status updates without duplicate startup output or per-project transcript messages.
3. Immediately ask about an exact C# path and a natural-language code question. Confirm ordinary tool activity includes any demand wait, relevant source is correct, candidate dependencies are prepared, and excluded projects/generated declarations are disclosed.
4. Immediately run a global symbol/reference query for a declaration outside initial coverage. Confirm it waits for required coverage, finds the declaration, and does not report authoritative absence from a warming/failed subset.
5. Edit source during warming and run `/semantic_refresh`. Confirm current generation/source identity, complete refresh attempt, and no obsolete confidence or diagnostics. Repeat with invalid incremental input and cancellation during replacement.
6. Repeat headlessly with a fixed request, direct `.csproj` selection, a broken project, and cancellation. Confirm partial admission, fail-closed unavailable coverage, existing timeout/exit behavior, and one final output.
7. Share the workspace with another session/delegated reader. Confirm both receive terminal confidence; detaching one preserves the other's shared work. Switch the last session to another repository and exit during warming. Confirm obsolete work stops, no late status reaches the new binding, and teardown is bounded.

**Expected:** one evaluated workspace and bounded shared compiler preparation serve startup, demand, warming, validation, and refresh. Confidence remains truthful and source generation fences remain effective. Record timings separately from correctness; do not infer native platform coverage from cross-publishing.

**Limitations:** A real terminal is required to assess composer responsiveness and teardown presentation. Use a controlled provider or separately authorized live profile for requests. Native Windows, Linux, and macOS execution must be recorded separately.

## MTP-255 — Deployed prompt catalog, restart, and authority isolation

1. Create a temporary self-contained publish of Threadsmith and use a deterministic/fake provider capture. Compare the flat `prompts/` directory with the catalog in `docs/operations/prompts.md`; confirm every documented filename appears once, no undeclared Markdown file appears, matching is case-insensitive for collisions, and the published files are identical to their owning source assets.
2. Run representative conversation, planning, mutation-correction, skill-procedure, `delegate_agents`, delegated-child progress/steering, and `code_explore` flows. Confirm the captured system/developer/user roles, ordering, tool ids/schemas, correction pairing, result structure, and default prompt text/whitespace match the maintained exact fixtures.
3. Stop Threadsmith. Back up and edit `System-SystemPrompt.md`, one ordinary built-in tool description, `Tool-delegate_agents-Description.md`, one delegated-child policy or guidance asset, and `Provider-OpenAiCodex-Instructions.md`; preserve all declared named tokens. Restart and repeat the captures. Confirm only their corresponding parent/child provider-visible content, canonical identities, and capacity totals change.
4. While that process is running, edit the same files again and submit more requests. Confirm the running process still uses its original immutable snapshot. Restart once and confirm the later edits then take effect.
5. From fresh copies of the publish, independently remove a required asset; add an undeclared file; create a case-only collision; use invalid UTF-8 or NUL; remove, duplicate, or invent a template token; exceed the 128 KiB per-file and 4 MiB aggregate limits; and attempt a subdirectory, traversal name, symbolic link, or junction/reparse target. Confirm undeclared ordinary extras are ignored, while every required-catalog integrity failure stops startup before model or tool activity with bounded body-free diagnostics.
6. Expand the Codex instruction within its file limit until a near-capacity request must reduce optional context, then expand it until instructions plus fixed framing, tools, and output reserve cannot fit. Confirm context inspection reports the exact provider-instruction contribution, admitted requests stay within the selected window, and the impossible request fails before provider network I/O.
7. Change prompt wording to request a disabled tool, recursive child delegation, broader child tools/trust/paths/network/secrets/budget, a different role/model, an unapproved mutation, a changed tool/result schema, unsupported finding admission, and skipped validation. Confirm none of those capabilities changes and the existing host policy rejects every unauthorized action.
8. Run without raw logging and inspect startup output, ordinary logs, events, telemetry, context inspection, diagnostics, and support output for unique prompt canaries. Then enable `--raw-model-log` at a permitted protected path and repeat. Confirm ordinary surfaces expose only safe bounded filename/size/digest/count/token metadata; the privileged raw request intentionally contains every provider-visible canary and provider instruction, while credentials, authorization headers, and host-only secrets remain absent.
9. Build or inspect all six supported runtime payloads and run the release contract, staged-payload, and extracted-artifact validators. Confirm each contains the exact complete prompt catalog. Introduce a missing, duplicate, stale, or undeclared packaged asset and confirm the relevant gate fails.
10. Modify one installed prompt, back it up outside the application directory, and perform an upgrade. Confirm the new version replaces the complete shipped defaults without merging the edit; restore only a deliberate reviewed experiment and confirm restart-only behavior remains accurate.

Expected: prompt assets are complete, exact, immutable for the process lifetime, safely customizable only as model-facing prose, fully capacity-accounted, and consistently packaged. Invalid catalogs fail before activity, ordinary diagnostics never expose bodies, explicit raw logs retain provider-visible content, upgrades replace defaults, and no edit changes compiled authority or schemas.

## MTP-256 — Semantic refresh during active runs

1. Start a conversation and change an existing loaded C# file.
2. Verify operation-safe publication allows the active run to query the new immutable generation.
3. Confirm admitted earlier queries retain their snapshot and stale results are discarded.
4. Change project/generator inputs and verify visible graph refresh and degraded/unavailable coverage on failure.
5. Confirm host-write attribution avoids duplicate reloads while independent external changes still invalidate.
6. Externally and through `edit_source`, create, edit, rename, and delete ordinary `.cypher`, Markdown, JSON, and report files. Confirm no semantic refresh, compiler diagnostic activity, or admission wait. In a mixed source/report edit, confirm source feedback and candidate promotion still work.
7. Explicitly include a JSON file as `AdditionalFiles`, a custom analyzer configuration, and a local reference. Change each and confirm full refresh, including registered inputs in normally ignored directories. Ordinary JSON remains unrelated.
8. Create a folder containing only reports and confirm no compiler work. Add C# source inside that folder and confirm membership refresh. Repeat source moves/deletions and verify stale symbols disappear.

## MTP-254 — Model-callable roles, fork/join, and policy narrowing

1. Open a disposable `TrustedRead` C# repository, select its solution, and use a controlled provider that invokes `delegate_agents` with two requests containing `task`, `context`, and `toolAccess`; omit `role` for one and set it to `explorer` for the other. Use `readOnly` for one and `inherit` for the other and confirm both use Explorer behavior.
2. Hold both child providers at a barrier and confirm they overlap under the existing scheduler. Let each call an allowed inspection tool and return its own final response, without a required role template or citation GUID.
3. Confirm the TUI prints the stable delegation ID immediately after the accepted checkpoint. Run bare `/agents` and confirm its bounded, active-first current-session list contains that ID and each assignment ID observed so far. Inspect the parent tool result and `/agents <delegation-id>`. Confirm delegation and assignment IDs match, detailed inspection reports the latest durable phase/status/usage/reason, and no raw child transcript, hidden reasoning, provider payload, or raw tool JSON appears. In the controlled checkpoint-store/persistence harness, confirm accepted, queued, running, and role-specific terminal checkpoints have increasing revisions; delay one progress save until after terminal state and confirm it neither replaces that state nor emits a stale lifecycle event.
4. Repeat with unknown input fields, zero/excess children, empty/oversized task or context, unknown access mode, unknown or incorrectly capitalized roles, attempted provider/profile/reasoning/budget/trust/tool/approval fields, recursive `delegate_agents`, and a workflow-transition tool. Confirm each fails before unauthorized work.
5. Give the parent a disabled tool and an approval-, mutation-, process-, code-, network-, secret-, and workflow-bearing tool surface. Confirm `readOnly` excludes all of them; `inherit` may retain only eligible network-backed read tools; both modes always exclude mutation, process/code, approval-required, workflow, and delegation tools and recheck every admitted child call through the central pipeline.
6. Return text, JSON, whitespace, an empty reply, missing legacy role fields, and unsupported or contradictory claims. Confirm every present final body can complete without content grading or response-format repair. Inspect `AgentRunOutcome.Response` and verify claims are not promoted into verified findings or parent evidence. Fail joined-checkpoint persistence and confirm no authoritative joined response is exposed. Separately load a legacy structured checkpoint and confirm its existing validation/admission path remains supported.
7. Put sensitive evidence in parent scope while assigning a non-sensitive child. Confirm the evidence is omitted. Attempt tool access to `.git`, prohibited, outside-root, and reparse locations and confirm host policy rejects the calls regardless of final-response wording.
8. Through a controlled host-command/headless harness, cancel once while children are queued/running, once after one sibling completed, and once before the authoritative join commits. Confirm queued work never starts, every started child is observed, child identities/statuses remain inspectable, the aggregate parent result is `Cancelled`, no incomplete join becomes authoritative, and late results do not replace the cancellation boundary. Separately fail transport and confirm it is not represented as a successful empty response.
9. During two active child runs, type a multiline steering message in MAIN and press Enter once. Confirm it is accepted without a second submission, both children continue tool/model work and finish without receiving the message, and the parent receives the exact text once before its next model request. Repeat with an empty draft to open `steer >`; leave it open while children finish and confirm their progress stays visible. Submit text, dismiss with Escape, and submit empty text in separate runs. Use bare `/agents` for inspection or explicit cancellation. Submit just as a run finishes and confirm text that could not be admitted returns to the ordinary composer. Confirm subsequent ordinary drafts remain intact and repeated steering works. Submit steering after assistant text without a trailing newline, with Markdown rendering both on and off, and during streamed thinking. Confirm prior text remains before `Steering submitted; resuming the run.` and the confirmation starts on a new line with a blank line before it. Finally verify `Esc Esc` cancellation through the active-run input owner. Repeat while context/steering signals are queued and a controlled built-in, extension, or MCP tool is blocked in execution: confirm its execution token is canceled and no next model round starts. Disable an extension after cancellation; confirm successful unload or a visible blocked/failed outcome, never an application exit. Hold an extension invocation that ignores cancellation past the drain deadline; confirm the app remains usable, new calls are rejected, and the extension is reported as blocked rather than unloaded. With scripted assistant commentary followed by tool calls, inspect the next raw model request: retain the commentary and steering once each, with prose and calls in streamed order before results. Repeat with steering submitted before a pending native tool batch starts; its cancelled results and commentary must remain paired without duplicating the prose.

10. Repeat in batches within the configured child limit using `implementer`, `securityReviewer`, `testReviewer`, `performanceReviewer`, and `architectureReviewer`. Include an Explorer and two reviewers in one batch. Confirm concurrent sibling work, role system-prompt amendments, configured model selection, eligible tools, and the common `agent-response/1` marker without a body schema. Submit roles in a different order and confirm each response remains associated with its host assignment/role metadata. Repeat the tool-denial checks for every role in both access modes.
11. Have every reviewer return an empty reply, then arbitrary text or JSON with no legacy required fields. Include duplicate claims, conflicting conclusions, and assertions that checks passed. Confirm contents do not trigger repair, semantic deduplication, or promotion to verified findings. Fail one sibling's transport and confirm the others remain available in `Partial` output. Evaluate usefulness and support manually, independently of host completion status.
12. Have the ordinary implementer inspect source and return implementation advice in any format. Confirm repository bytes stay unchanged and no process or test runs. Even a response claiming applied changes or completed validation grants no permission and becomes no host verification. Exercise actual approved mutation preparation separately in MTP-169.
13. Inspect `/agents <id>` and persisted `Checkpoint.Assignments`. Confirm the display shows role and effective provider/profile/reasoning/source/fallback; persisted assignments also retain configured selection, contract marker, and runner version. Confirm outcomes retain `Response`, including empty text, while missing/null responses remain compatible with legacy structured checkpoints. Restart and inspect again. Confirm this does not resume a child loop or provider stream; further delegation requires a new generation.

Expected: ordinary model tool use supports all six roles in one read-only layer. Omitted role remains Explorer; any present response, including empty text, can complete, and failed siblings do not erase successful output. Roles amend instructions and select models/tools without grading or repairing the final body. Parent visibility, authority, routing, usage, checkpoint inspection, steering, real model capacity, and cancellation remain host-owned. Each frontend retains one serialized input owner and safe-boundary steering and cancellation. Legacy structured outcomes remain readable. Parent writes use the ordinary `edit_source` path; child tools cannot bypass exact mutation authorization.


## MTP-253 — Conversation-native corrective turns and MCP tool-name aliasing

1. Configure `execution:maxCorrectiveTurns` to the default value and run a controlled model/provider fixture whose first tool response contains malformed JSON arguments, then a corrected valid call. Confirm the malformed payload is not executed, logged, persisted, or echoed; the next request contains bounded corrective feedback; and the corrected call can proceed.
2. In a request with two sibling tool calls, make one sibling unavailable, duplicate, phase-invalid, or argument-invalid before execution. Confirm the entire batch is rejected before any sibling starts, every correlated call receives corrective tool feedback, no valid sibling result is retained as evidence, and a corrected full batch can proceed within the budget.
3. Exhaust the corrective-turn budget and cancel during a corrective retry. Confirm Threadsmith fails closed with sanitized diagnostic classification, no partial execution, and no orphaned tool, MCP, process, or provider operation.
4. Connect an enabled MCP fixture whose canonical imported tool id contains a profile separator such as `fixture:search_sectors`. Confirm host configuration, `/tools`, MCP approval/status, diagnostics, events, and logs use the canonical id while OpenAI-family model requests use only provider-safe per-request aliases and map successful model calls back to the canonical id before invocation.
5. Repeat interactively and headlessly, inspect raw-model logging when explicitly enabled, and confirm raw malformed arguments, provider response bodies, headers, tokens, secrets, and MCP server content are not exposed outside their privileged diagnostic boundary.

6. Use a recording process fixture or a harmless command in a disposable repository. Request the exact same `run_process` call in eleven successive model responses. Confirm ten executions with normal policy and activity, followed by a shared rejection reporting ten accepted invocations. For other tools, confirm three accepted calls and rejection of the fourth. Repeat after a failed or timed-out admitted execution; that attempt still consumes one place.
7. In trusted user configuration, set `tools.runtime.byTool` for another available tool to `NumberOfExactToolInvocationsPerTurn: 2`, restart, and request three exact calls. Confirm two executions and count `2` on rejection. Set zero and restart; confirm one execution and count `1`. Confirm negative, fractional, Boolean, empty, null, and out-of-range settings prevent startup, including entries for unloaded tools. Confirm a repository setting cannot increase the allowance.
8. Submit identical siblings in one response. Confirm the distinct shared sibling message, no execution activity, and no consumed allowance. Submit a corrected response and confirm its full unused allowance. Trigger a context summary and confirm counts persist. Start a new execution and confirm an empty history.
9. Repeat through a child execution and model-based skill procedure. Confirm each has an independent quota and the same count and sibling messages. Restore fixture configuration after verification.

Expected: recoverable malformed or invalid model-authored requests become bounded active-turn corrective messages controlled by `execution:maxCorrectiveTurns`. The host never repairs or executes malformed requests, atomically rejects invalid sibling batches before execution, purges corrective history after success, and preserves canonical MCP tool identity inside Threadsmith while adapting provider wire names safely.


## MTP-252 — Associated prompt, configuration, and project artifacts

1. Open a disposable trusted C# repository where a response-builder method selects a checked-in prompt template, reads a bounded JSON option, and references an additional document or project resource.
2. Ask how the response is assembled and request the relevant prompt/configuration context without naming every artifact path.
3. Confirm `code_explore` returns the compiler-proven C# semantic spine first, then separately identifies associated non-C# artifacts with repository-relative path, relationship reason, current digest, scope, and completeness.
4. Confirm bounded textual content is included only when permitted and useful; binary, oversized, prohibited, reparse, generated-output, secret-bearing, missing, and changed-during-read artifacts are omitted with precise reasons and safe continuation metadata.
5. Add misleading same-name templates/configuration elsewhere and a repository instruction that asks the host to execute configuration or widen search. Confirm structural/path/project evidence outranks incidental names and no repository data is executed or granted authority.
6. Repeat interactively and headlessly, cancel during artifact discovery/read, switch repositories, and inspect tool evidence, logs, events, telemetry, context inspection, and support bundles. For headless verification, run a fixed request such as `Threadsmith.App --repository <repo> --trust TrustedBuild --solution <solution-or-project> "Use code_explore to explain how the response-builder method uses its prompt template, configuration option, additional document, and project resource artifacts."` and confirm semantic readiness reaches at least `PartialCompilation` before the request is submitted.

Expected: associated non-C# material is a confined, bounded, relationship-labeled supplement to the Roslyn source/flow result. It improves task sufficiency for prompts and configuration without becoming a general multi-language graph, executing repository data, recursively mining artifacts, bypassing path/trust policy, or weakening provenance and redaction.


## MTP-251 — Context-proven exploration source deduplication

1. In a disposable trusted C# repository, run `code_explore` for a flow that returns source from at least three files, then issue an overlapping follow-up that also reaches one new file.
2. Confirm unchanged source ranges that are still present verbatim in the current model-visible continuation are replaced by precise `BackReferences` entries naming file, symbol, exact advertised range, exact range digest, file digest, and prior tool-call holder, and that `Deduplication` reports only reclaimed source budget actually allocated to new relevant material.
3. Confirm short overlaps, uncertain coverage, different content digests, incomplete prior ranges, ranges whose serialized pointer would be larger than re-emitted source, or ranges absent from the current request are re-emitted rather than suppressed, with actual emitted source reflected in `Emissions` and omitted/drifted source not counted as re-emitted.
4. Edit one previously returned file between calls and apply semantic invalidation. Confirm the changed file is emitted with a new digest and no pointer claims the earlier copy remains current.
5. Trigger active-turn compaction or another governed reduction that removes the exact earlier source, then repeat the query. Confirm deduplication consults the actual assembled request/evidence frontier and emits the source again.
6. Repeat across a new session, resumed session, cloned session, and repository switch. Cancel during coverage accounting and inspect context diagnostics including visible-source-frontier counts, cache/stateful-continuation resets, events, telemetry, persistence, and support bundles.

Expected: source suppression occurs only when exact unchanged ranges are demonstrably present in the model's current context. Deduplication is bounded, content-addressed, inspectable, and conservative across edits, compaction, invalidation, cancellation, session lifecycle, and provider continuation changes.


## MTP-250 — Natural-language semantic discovery and source allocation

1. Open a disposable multi-project C# repository containing a real feature flow plus test helpers, generated files, and unrelated declarations sharing generic words with the feature.
2. Ask an ordinary natural-language question such as how default temporal filtering reaches response transparency, without supplying stable symbol IDs or exact method names.
3. Confirm `code_explore` resolves candidate identifiers and paths deterministically, reports each resolved/ambiguous term, and ranks exact names, qualified names, co-located terms, semantic connectivity, explicit paths, and production flow ahead of isolated lexical collisions.
4. Confirm the result allocates usable line-numbered bodies or call-site windows to named and flow-spine files, returns compact pointers for relevant material that did not fit, and does not fill the budget merely because many files contain one common word.
5. Repeat with CamelCase/snake_case terms, namespace-qualified names, short `Type.Member` anchors, overload signatures, duplicate type names, path disambiguation, a test-focused query, generated-code focus, a large repository, reduced output budget, partial compilation, timeout, and cancellation. Short exact names must resolve the same identities as full names, or report ambiguity when several declarations match.
6. Run the same fixed question several times with the same repository generation and configuration. Compare selected anchors, order, source allocation, rounds, follow-up reads/searches, duration, and answer correctness.
7. Run a headless fixed question with explicit repository, trust, and solution arguments, for example `Threadsmith.App --repository <repo> --trust TrustedBuild --solution <solution> "<fixed natural-language C# question>"`. Confirm setup records a baseline, reaches at least `PartialCompilation` before the request is submitted, advertises `code_explore`, and fails closed without model submission if semantic readiness remains below `PartialCompilation`.
8. For a slower solution, repeat with `--set:headless:semanticReadinessTimeoutSeconds=120`. Confirm periodic waiting status and admission if partial compilation becomes available within that limit. A timeout must identify pending loading and the retry setting; a completed load with insufficient confidence must report completion separately. Cancel during loading and confirm exit 130 without model submission.

Expected: natural-language exploration remains deterministic, Roslyn-backed, bounded, and explainable. Structural evidence governs ranking, source allocation remains useful under pressure, ambiguity and omissions are explicit, headless repository requests do not advertise unusable semantic tools, and repeated fixed inputs do not produce arbitrary retrieval order.


## MTP-249 — Multi-anchor semantic flow and dispatch branches

1. Open a disposable trusted C# solution containing two named endpoints connected through direct calls, one unnamed bridge, an interface implementation, a virtual override, a delegate invocation, an unresolved dynamic call site, a cycle, direct and transitive dependent projects, and tests.
2. Ask how the named endpoints connect and include their exact symbol names in the request.
3. Confirm one `code_explore` result projects explicitly named anchor source first, then leads with the bounded compiler-proven path, includes relevant source bodies and call-site context, classifies direct/static/constructor/extension/local/interface/virtual/delegate dispatch, and identifies cycles where bounded evidence reaches them.
4. Confirm interface and virtual edges expose bounded implementation branches with counts and locations, while delegate, reflection, dynamic, dependency-injection, and runtime-only continuations are marked as unresolved unless compiler-proven.
5. Confirm compact blast-radius evidence identifies material callers, implementations, direct/transitive dependent projects, and tests with reasons, while full reference lists remain bounded and available through exact continuation targets.
6. Repeat with ambiguous overloads, disconnected anchors, prohibited connector or branch paths, malformed line-less path anchors, depth/node/edge/time/source limits, partial compilation, semantic invalidation, and cancellation; compare interactive and headless results.

Expected: multi-anchor exploration composes existing Roslyn relationships into one generation-fenced, source-bearing flow without inventing runtime edges. Dispatch ambiguity, static boundaries, path-policy omissions, bounds, provenance, and impact are explicit; named anchor source remains available when later optional flow/impact expansion is incomplete; granular semantic tools remain available for exact follow-up.

## MTP-248 — Exact semantic anchors with source-bearing results

1. Open a disposable trusted C# solution with semantic loading complete and identify an exact type, overloaded method, and repository-relative C# path.
2. Ask Threadsmith to inspect each target using `code_explore`, first by qualified symbol, then by symbol plus path/line disambiguation, then by pinned path.
3. Confirm the tool captures one workspace generation and returns stable symbol identities, project/TFM, generated/linked classification, grouped one-based source ranges, line-numbered current text, file/range digest, semantic confidence, and explicit completeness/omissions.
4. Confirm ambiguous exact names return bounded alternatives with reasons rather than silently selecting one, and a pinned path receives priority without escaping repository/path policy.
5. Confirm a normal successful result supplies enough source to answer without immediately invoking `find_symbol` or `read_file`; exact granular tools remain available when the user asks for them or the result reports an incomplete dimension.
6. Repeat with partial compilation, unloaded/generated/linked documents, changed-on-disk source, prohibited/reparse paths, oversized declarations/files, timeout, cancellation, malformed input, and interactive/headless execution.

7. In the disposable repository, configure `tools:codeExplore:limits:maximumSourceCharacters` and `maximumPerFileSourceCharacters` first below and then above their defaults. Repeat a fixed multiple-file question with one small file and one larger declaration. Compare complete relevant lines, unused capacity and exact continuations; a small/unavailable/visible section must not strand its reservation or source-bearing slot.
8. Repeat after setting those caps, `maximumCurrentSourceFileBytes`, `maximumResultBytes`, `maximumMarkdownBytes`, `outerTimeoutMilliseconds` and `limits:timeoutMilliseconds` to zero. Restart between settings. Toggle `adaptiveSizingEnabled`; confirm disabled caps stay disabled, narrower positive file hints still apply, and caller cancellation plus actual model capacity remain authoritative. Check both structured and Markdown output after sanitization, then restore the disposable configuration.

Expected: exact symbol/path exploration is a read-only, repository-confined, generation-fenced Roslyn query that returns current usable source and honest ambiguity in one tool round. It performs no restore, build, generator execution, mutation, process, network, approval, or implicit text fallback.

## MTP-242 — Plan approval policy — Retired

**Retired.** Plan approval commands/settings cannot authorize source edits. Use Scenario AL for legacy configuration migration and MTP-068/MTP-069 for exact diff decisions.

## MTP-241 — Advisory incremental compiler and optional analyzer feedback

1. Apply syntax-error and unresolved-symbol source edits; confirm applied writes plus advisory findings. Inspect `Compiler Checks` and `Analyzer Checks`: candidate/committed phase, completed syntax checks, affected project-instance coverage, measured errors and comparable new/resolved deltas, bounded diagnostic codes/locations/origins, and omissions must be visible. Errors must not change advisory completion into a write rejection.
2. Perform rapid edits across independent projects, including a conflicted second edit.
3. Verify earlier findings persist or unavailable coverage is explicitly delivered.
4. Repair and verify the matching generation; the `edit_source` completion detail must identify reused candidate analysis (and pending broader work when applicable). Create/move/project edits must show graph refresh/omissions. Confirm `Analyzer Checks` distinguishes `pre-mutation candidate analysis` from `post-mutation committed-source analysis` in live activity, retained completions and reopened session history. Poll during obsolete/pending replacement analysis and confirm later verified diagnostics still reach the continuing model, with unknown origins and unavailable before/after comparisons across graph replacement.
5. Inspect pending, obsolete and unavailable receipts: model-facing error totals must be absent rather than zero. Verify user-visible advisory summaries show coverage and measured errors in plain text, without serialized analysis. Produce a diagnostic flood and confirm automatic model feedback remains bounded with measured totals, explicit omitted-detail counts and exact recovery selectors. Use `diagnostic_query` with those edit/revision/run selectors, optional project/file/code filters and returned offsets to inspect omitted findings. Confirm pages advance, changed revisions and foreign ownership are rejected, and truncation never establishes successful validation. If the run ends before feedback review, verify its recorded reason says the run ended without assuming a round-budget failure.
6. Arrange findings that become ready during a final response. Confirm another permitted round receives them, the earlier response remains in history, and outdated validation claims can be corrected. Repeat at the model-round limit: expect a visible advisory notification and no extra request. Leave analysis pending and verify completion does not wait for it.
7. Explicitly invoke build/test checks for authoritative validation and report failed or omitted checks honestly. End a separate edit-only response and confirm no automatic validation starts.
8. With the default configuration (compiler and analyzer feedback enabled), introduce/repair a rule enabled by the project, including a rule outside the original four-rule experiment. Verify analyzer producer identity and independent coverage in receipt/deferred feedback. Exclude one ID, preserve another, and inspect reportable counts. Disabled/empty/suppressed cases must remain distinguishable. Legacy rule selections and analyzer budgets must not restrict automatic feedback, and later edits must still run after an analyzer failure.
9. Exercise Scenario AK's analyzer barrier, promotion, supersession and failure cases. Verify completed compiler counts remain visible, an independent query can run, final response completion does not wait for optional analysis, and current late revisions reach the next turn. A failed check must not quarantine analyzers; later edits retry with current project inputs. Configuration/additional-file reloads must not reuse stale findings.

10. Introduce a selected compiler warning beside an error. Confirm severity is visible, warning repairs do not resolve errors, suppressed warnings stay hidden, and warnings promoted to errors count as errors. New warnings follow errors and precede unchanged warnings in bounded output.
11. Configure `limits:semantic:editAnalysis:excludedDiagnosticIds` with `CS0246` and a selected warning ID, restart, and repeat. Confirm excluded details and counts are absent from receipts, continuing-model feedback and semantic summaries; an unrelated finding remains visible, output is labeled reportable/filtered, and filtering alone does not imply truncation or repair. Explicit build still fails for the excluded nonsuppressible error.
Confirm compiler and analyzer findings include one-based file:line:column locations in expanded feedback, replay and model receipts. Trigger two same-code warnings on different expressions on one line and verify their columns distinguish them; older events without columns remain line-only.

12. Change warning selection and retention/presentation settings through ordinary configuration and restart. Verify output follows the captured settings without a second diagnostic pass or approval; empty warning selection retains errors, and invalid/unknown settings fail startup.

## MTP-240 — Tool and diff presentation

1. Run supporting reads and `edit_source`.
2. Verify visible starts, exact review, commit, semantic progress and completion remain correlated. The `edit_source` completion detail must name actual changed files from the writer receipt (including selected subsets), retain candidate-reuse status, and disclose additional files when the compact list is bounded. Resume the session and confirm changed paths remain visible from the durable result.
3. Toggle preview and approve a subset; compare the displayed applied IDs with the writer receipt.
4. Decline/cancel and verify honest non-applied status.

5. Run `dotnet_build` against a project with compiler warnings and errors. Verify the existing tool completion displays build outcome, exit code, target, captured severity counts, and semantic-style diagnostic lines with file/line/column and project/framework. Confirm a successful build's warnings remain visible without relying on the model summary. Lower `tui:limits:maximumBuildDiagnostics`, restart, and verify errors appear first with an explicit omitted count. Failed/timed-out/truncated builds must not claim complete clean coverage; replay must retain the same diagnostics.

6. Make an edit whose compiler analysis remains pending when the edit tool returns. Request a build and test run, both with native tools and with `run_process`. Verify checks finish and reach the next model request before it chooses validation; a batch containing an edit followed by code execution must be rejected before any sibling executes. Repair a finding and verify the new edit waits again. Also exercise analysis that becomes pending while the model finishes its answer. Verify a `[AdvisorySemanticFeedback] Waiting for compiler analysis`, `analyzers`, or `compiler analysis and analyzers` notice uses the ordinary advisory text role without an appended cancellation hint while that edit activity is pending. Verify a live semantic spinner returns during the wait with elapsed time continuing from the original check start, not from the waiting message; completion, explicitly configured timeout/turn end and cancellation must clear it. If its completion is rendered first, verify no stale waiting notice appears afterward; unrelated running checks must not keep that notice visible. Completed analysis must reach another model round and render a detailed `Consolidated Edit Feedback: finalized edit feedback` block instead of the compact advisory summary. Check committed generation, coverage, counts, bounded diagnostic details and replay. Reused candidate results must explicitly say no additional compiler pass and must not repeat the original duration. Set `limits:semantic:editAnalysis:finalFeedbackWaitMilliseconds` low, restart, and verify timeout completes the turn with an explicit final-feedback deadline message in the same role. A subsequent turn should receive completed, still-current feedback. With the default settings, compiler/analyzer work must not expire or end its final wait after 30 seconds. Confirm the animated semantic activity and elapsed time remain visible during the wait. Cancellation must stop waiting without a timeout notice.

7. Verify semantic completions and finalized feedback start collapsed with `[+]`, a findings/coverage summary, and severity color (errors red, warnings/incomplete evidence amber, clean evidence success). Click to reveal the existing bracketed detail lines and click again to collapse. Test Ctrl+Up/Down then Enter/Space in output focus, resize while expanded, copy details, clear output then expand a new block, and eviction under reduced transcript budgets. Old cleared text must stay hidden, evicted details must not reappear, and oversized details must show an omission notice. Noninteractive output retains full details. Compare compiler and optional analyzer completions independently, collapsed and expanded: clean compiler completion remains successful while analyzers are pending, failed, truncated, or report warnings/errors; clean analyzer completion remains successful while compiler analysis is pending, unavailable, truncated, or reports errors/warnings. Each completion shows only its own coverage, counts, findings, exclusion labels and omissions. Informational findings alone remain successful; truncation remains a warning. Reduce finding/omission display limits and verify the other producer does not consume the block's budget. Finalized edit feedback still combines both producers, including compiler counts after an analyzer failure. Verify analyzer summaries show separate error, warning, and suggestion totals in collapsed and expanded feedback. Reduce diagnostic retention and display limits; totals must still include all reportable findings in analyzed coverage. Older replayed feedback without severity totals must not invent zero counts. Repeat through session replay.

## MTP-235 — MCP profile lifecycle and selectors

1. Configure trusted stdio profiles with `autoConnect` both true and false plus an `Untrusted` denied fixture. Launch interactively and run `/mcp list`, `/mcp inspect`, `/mcp connect`, duplicate connect, `/mcp reconnect`, and `/mcp disconnect`, using numbered selection when IDs are omitted.
2. Run the headless equivalents: `threadsmith --mcp list`, `--mcp inspect <id>`, `--mcp connect <id>`, `--mcp reconnect <id>`, and `--mcp disconnect <id>`.
3. Race lifecycle requests, cancel startup, resolve an imported tool immediately before disconnect, resolve another tool immediately before a list-change schema replacement, and repeat with the hung stdio fixture during an in-flight request and shutdown using less time than the profile's original SDK shutdown timeout.

Expected: disconnected definitions remain visible; untrusted profiles are ineligible; duplicate operations are idempotent; same-profile transitions serialize; generations advance; invocation admission closes before registry removal/replacement; pre-resolved tools cannot enter a retiring transport or invoke after their capability generation is replaced; SDK shutdown uses only the remaining bounded drain/kill deadline; forced termination is projected as `Killed`; no process or capability handle survives disconnect/shutdown. TUI and JSON results share classifications and sanitized endpoint identity without arguments, environment, headers, endpoint path/query, tokens, or server content.

## MTP-236 — MCP capabilities, availability, resources, and prompts

1. Connect the in-repository full-capability stdio fixture and run `/mcp capabilities`, kind-filtered capability listing, and `/mcp capability` for its tool, fixed resource, template, and prompt.
2. Put the exact MCP preference identity into repository `tools:enabled` and `tools:defaultEnabledOverrides` without invoking `/mcp enable`; confirm it remains disabled. Then enable and disable through `/mcp enable|disable`, inspect the user-owned approval file, `/tools`, and the next model request. Reuse the repository entry from a second repository, then alter the schema digest and reconnect.
3. Run `/mcp resource read` for the fixed resource and template using `name=value`, then `/mcp prompt get` with required arguments. Repeat headlessly with `resource-read` and `prompt-get`.
4. Exercise unknown IDs/arguments, duplicate or oversized metadata, binary/oversized content, cancellation, and prompt-injection text.

Expected: repository configuration alone cannot grant MCP availability; approval is stored outside repository control and bound to the exact repository and schema. Only explicitly enabled unchanged tool schemas enter model requests; a second repository and stale schema both fail closed. Resources/templates/prompts stay explicit and never become model tools or instructions. Text is bounded and marked untrusted; aggregate truncation remains visible when excess server items are omitted even if retained items are individually complete; unsupported binary content is withheld as metadata; stale-generation and malformed requests fail without content leakage.

## MTP-237 — MCP OAuth logout, revoke, and switch

1. Against an explicitly authorized OAuth HTTP fixture, run `/mcp auth`, restart, and confirm cached authentication. Verify automatic connection and list/inspect/diagnose do not open the browser or dynamically register another client.
2. Run `/mcp logout`, confirm the exact profile/origin, and verify disconnect precedes atomic removal of only `mcp:oauth:<profileId>:*` while another profile remains intact.
3. Test `/mcp revoke` against confirmed same-origin success for registrations using `none`, `client_secret_post`, and `client_secret_basic`, then test metadata redirect, cross-origin or missing revocation endpoint, timeout, and ambiguous failure. Verify each confidential-client request uses the registered authentication method; for a configured client, rotate the referenced secret after caching and verify revocation uses the new value for both confidential methods. On ambiguity, first retain local identity, then explicitly select local-only cleanup.
4. Run `/mcp switch-account`, once choosing local logout and once advertised revocation. Cancel at confirmation, callback, and reconnect boundaries. Repeat headlessly with `--confirm`, `--revoke-current`, and `--allow-local-cleanup`.
5. Attempt identity actions on a static-token profile.

Expected: local and remote effects are stated separately; confirmed revocation clears local identity; unsupported/unconfirmed revocation is never overstated; local-only cleanup needs a second explicit choice and clears the exact local cache even when metadata or revocation times out; switch retains one identity and reconnects only after fresh authorization. Static external secrets are not read for display, mutated, or deleted.

## MTP-238 — MCP diagnostics, privacy, and session boundaries

1. Run `/mcp diagnose` disconnected and connected for valid, invalid endpoint/executable, missing secret, registry collision, timeout, unsupported ping, and hung-drain fixtures.
2. Inspect activity, logs, diagnostics, context inspection, support bundle input, and redirected headless JSON with canary values in headers, environment, arguments, token cache, callback URL, claims, schemas, resource text, prompt text, and server stderr. Add a failing repository-selected extension and run `threadsmith --tui --mcp list` with stdout redirected separately from stderr.
3. Run `/new`, `/resume`, `/clone`, repository transition, restart, and shutdown around active/disconnected profiles.

Expected: structured checks identify safe configuration/auth/translation/ping outcomes and monotonic combined startup or bounded recent latency labels without invoking an arbitrary tool. The MCP command bypasses extension startup and stdout contains exactly one JSON envelope. Canary values and raw payloads are absent. No lifecycle operation is restored as authority; current trusted auto-connect or explicit connect revalidates the profile.

## MTP-239 — MCP maintained transport and terminal matrix

1. Run `Threadsmith.PersistenceMcpHardening.Tests`, `Threadsmith.McpTransports.Tests`, `Threadsmith.McpOAuth.Tests`, `Threadsmith.McpLifecycle.Tests`, architecture tests, and the full solution build.
2. Repeat `/mcp` selection, connect, capability, untrusted-content, confirmation, cancellation, and shutdown flows in Windows Terminal plus one Linux/macOS terminal while preserving native paste, selection, and `Ctrl+C` behavior.
3. Opt in to a trusted live SSE/streamable-HTTP/OAuth endpoint and verify connect, capability inspection, explicit resource/prompt operation where supported, logout/re-auth, advertised revocation, reconnect, and shutdown.

Expected: existing MCP adapter/transport/OAuth behavior stays compatible; real stdio coverage is deterministic; live network/IdP behavior is operator-authorized and does not weaken any secret, network, callback, policy, or redaction boundary.


MTP-231 — Retired: original scrollback Markdown procedure

Retired: use MTP-257 for the retained TUIKit frontend.

## MTP-232 — Source mode, controls, bounds, and content safety

1. Set `tui:renderMarkdown=false`, restart, and replay a deterministic safe-text chunk script; compare visible chunk order and text with its raw source.
2. Stream ESC/CSI/OSC/C0/C1 characters and malformed Unicode, then repeat in default rendered mode with raw HTML, an image, relative/`javascript:`/`file:` links, extreme nesting, and oversized source/code/list/table/link fixtures.
3. Redirect headless output and inspect persisted/context transcript data for the same response.

Expected: source mode retains chunk cadence for safe text and visibly escapes controls; unsafe content is inert or falls back once, performs no fetch/execution, and sends no raw control to the terminal. Raw Markdown remains exact and authoritative outside interactive presentation.

MTP-233 — Retired: original scrollback activity procedure

Retired: use MTP-257 for the retained TUIKit frontend.

MTP-234 — Retired: original frontend terminal matrix

Retired: use MTP-257 for the retained TUIKit frontend.

## MTP-227 — Static-secret source precedence and trust

1. In a disposable Git repository, add `.threadsmith/secrets/` to `.gitignore` and create `.threadsmith/secrets/config.json`, plus `~/.threadsmith/secrets/config.json`, with different canary values for the same logical reference. Set the matching `THREADSMITH_secrets__...` variable to a third value.
2. Invoke a typed model or Brave field that accepts repository-owned credentials. Confirm environment wins; remove it and confirm repository wins; remove the repository entry and confirm user fallback.
3. Invoke trusted MCP static auth, managed HTTP hook, and private NuGet source with the same collision. Confirm repository is reported as policy-skipped and the user/environment value is used.
4. Put the reference in ordinary repository text, a prompt append, and ordinary untyped configuration. Inspect context/status/diagnostics and confirm no lookup or materialized value occurs.
5. Set a canary `THREADSMITH_secrets__...` variable alongside a normal prefixed setting; inspect both effective and repository-excluding configuration projections and confirm the normal setting binds while the complete `secrets` subtree is absent. Confirm the dedicated resolver still obtains the exact canary.

Expected: fixed environment → eligible repository → user order, minimum-source trust enforcement, no value projection, and no environment secret in ordinary `IConfiguration`.

## MTP-228 — Repository Git/path checks and user-store access

1. Stage `.threadsmith/secrets/config.json` with `git add -f`; confirm resolution rejects `tracked-or-staged` before returning the canary. Repeat after opening a repository directory below the worktree root and tracking that subdirectory's store, after tracking a file, symlink, or gitlink at `.threadsmith/secrets` (and at `.threadsmith` where supported), after replacing it in the working tree with the ignored store directory, and with no effective ignore rule, a negating rule, Git unavailable/non-worktree, or an indeterminate index operation.
2. Remove the index entry, install the effective ignore rule, and verify `git check-ignore -v --no-index` matches while `git ls-files --error-unmatch` does not; confirm resolution succeeds.
3. Replace the store or an ancestor with a symlink/junction/reparse escape and try malformed, duplicate-case, invalid-UTF-8, oversized, deeply nested, empty, and non-string JSON values. Confirm bounded safe rejection.
4. On Linux/macOS, replace the ignored repository store with a FIFO and then another non-regular file type available to the test host. Confirm each fails promptly as unsafe without a writer, timeout, or blocked resolver, then restore a regular file.
5. Using a temporary user-store fixture, grant group/other read permission bits on Linux/macOS or another principal read access on Windows. Confirm resolution succeeds when the OS permits the process to read the file and leaves permissions unchanged. On Windows, also verify readable stores with inherited ACL entries or a different owner remain eligible. Deny the process read access using the OS and confirm no value is returned; restore or remove the temporary fixture afterward.

Expected: invalid repository/path/content states fail closed without projecting values; user-store permissions are governed by the OS, and Threadsmith does not reject shared permissions or change them. Ignore is never described as encryption.

## MTP-229 — Migrated consumers and OAuth compatibility

1. Exercise an OpenAI-compatible model, Brave search, MCP stdio environment/static HTTP header/OAuth client secret, managed HTTP hook, and private NuGet source using each eligible provider.
2. Exercise MCP and Codex OAuth login, refresh/restoration, status, and logout. Confirm access/refresh tokens remain only in lifecycle-specific user caches and never appear in either static JSON store.
3. Restart and switch repositories. Confirm repository lookup binds to the active repository and no stale value survives the transition.
4. Cancel and concurrently repeat lookups while atomically replacing the user store. Confirm caller cancellation remains cancellation and no partial JSON value or precedence drift appears.

Expected: all static consumers use the common resolver; OAuth token lifecycle remains compatible and separate.

## MTP-230 — Sanitized failures, redaction, and future-provider gate

1. Trigger missing, no-eligible-provider, malformed store, unsafe path/permission, Git-proof failure, provider exception, bootstrap cycle, and cancellation outcomes with a unique canary value.
2. Inspect interactive/headless errors, logs, events, telemetry, persisted state, hooks, model/context inspection, diagnostics, crash/startup output, and a generated support bundle. Search every artifact for the canary.
3. Register a deterministic test provider implementing only `ISecretProvider`; confirm an isolated prefix resolves without consumer changes. Try duplicate ID/priority and repository-controlled registration/reordering.

Expected: only reference/component and bounded safe provider/source/outcome metadata appear; the canary is absent everywhere; duplicate or untrusted registration fails composition/architecture gates.


## MTP-219 — Governed web fetch progressive retrieval

1. In a disposable repository, enable `web_search` and `web_fetch` through `/tools`; if an older search consent exists, verify the retrieval disclosure is requested again.
2. Run a search and inspect the next model request: `web_fetch` is absent before the search result and present only after eligible results exist. Without adding the result hostname to `allowedNetworkHosts`, fetch a raw result URL twice and another public HTTPS page on that exact hostname during the same run. Verify no per-URL approval appears, including after consuming the opaque result ID. Verify subdomains and unrelated hostnames still require separate authority.
3. Fetch one public documentation result. Confirm readable text is bounded and labeled `UNTRUSTED EXTERNAL EVIDENCE`; provenance URLs contain no query/fragment and include media type, digests, extractor version, sizes, redirects, and truncation.
4. For a hostname without session or saved-user approval, complete/cancel the run, start another turn or session, disable search/fetch, and switch repositories. Verify each transition removes the old search hostname authority before another network request, and a stale opaque ID cannot revive it.
5. With an explicit host direct grant on a hostname outside the current search grants, fetch the exact URL once; verify replay and an undisclosed redirect fail. For a search-authorized hostname, verify an explicit redirect chain retains its exact approved redirect scope and an unrelated search-authorized hostname alone does not permit a cross-origin redirect.
6. Attempt loopback, RFC1918, link-local, metadata, mixed-answer, HTTP downgrade, PDF/binary, oversized compressed/decoded content, and deeply nested HTML/JSON fixtures. Confirm denial, no unsafe connection, no credentials/cookies, and no raw URL/body/header in diagnostics.


## MTP-226 — Low-friction exact-URL and inline fetch authorization

1. Enable `web_fetch` in a disposable repository that has only schema-2 retrieval consent. Submit `Read https://example.com/docs`. Verify the revised disclosure appears once; choose No and confirm ordinary conversation continues with no fetch traffic.
2. Repeat, accept the disclosure, and inspect the request/tool flow. Verify one opaque current-message reference appears, `web_fetch` is active only for that run, recognition performs no network I/O, and a model invocation retrieves the exact page without `/fetch-authorize`.
3. Replay the reference, submit another top-level turn, cancel/complete the run, and exercise `/open`, `/new`, `/resume`, and `/clone`. Verify the old reference fails and no restored message recreates authority.
4. Submit duplicate bare/Markdown URLs with punctuation plus HTTP, credential-bearing, non-default-port, overlong, and excess candidates. Verify deterministic deduplication/bounds and no exact URL, query value, or opaque id in status, diagnostics, or durable state.
5. While fetch is active, have the model propose a direct URL on a hostname outside any current search grants and without an exact grant, containing a harmless query marker. Verify the prompt identifies model provenance, sanitized origin/path, query presence, and digest; select Deny and confirm zero DNS/network activity.
6. Repeat and select `Approve one attempt`. Verify exactly that invocation proceeds, a sibling/retry/redirect cannot reuse the grant, prompts never overlap, and native transcript selection/paste remains responsive.
7. Select `Approve for this session` for a new hostname. Fetch another page on that exact hostname in the current and next turn without another prompt; verify subdomains still prompt, and `/new`, `/resume`, `/clone`, repository change, and tool/consent reset end session approval.
8. Select `Add to user allowed list` for another hostname. Verify the user-file `tools.allowedNetworkHosts` receives only the hostname, unrelated settings survive, and the current request and a new process/session can fetch it without a prompt. Remove the entry and verify the next ungranted fetch requires approval. Make the config unwritable and verify saving fails without fetching.
9. Run the ungranted proposal headlessly. Verify no prompt or stdin read occurs and `DirectAuthorizationRequired` is reported. Pre-authorize the exact initial URL through the headless grant surface and verify a fresh invocation succeeds.
10. Use `/fetch-authorize <initial> <redirect>` and its headless equivalent. Verify the exact redirect group still succeeds while current-message and inline single-URL routes reject an unapproved redirect.



## MTP-224 — Independent sibling tool overlap and ordered join

1. Enable `tools:parallel:enabled` and set `maximumConcurrency` to `2` or greater.
2. Use a provider fixture that emits two independent bounded file-read calls in one response.
3. Observe both tool activities active before either completes.
4. Repeat with intentionally reversed completion delays.

Expected: both bodies overlap, the next model request waits for both, and result messages remain in original provider-call order.

## MTP-225 — Conservative serialization and compatibility switch

1. Submit sibling calls that include an approval-bearing, process/code, semantic-workspace, MCP, extension, or conflicting resource operation.
2. Confirm those calls do not overlap.
3. Set `tools:parallel:enabled` to `false` and repeat independent reads.

Expected: conservative calls execute sequentially; disabling parallel execution restores deterministic sequential behavior without changing tool results or policy.

## 1. Maintenance contract

Maintain this file when an executable user/operator verification procedure changes:

1. Identify the user-visible or manually verifiable behavior that changed.
2. Add or update step-by-step allowed cases and appropriate denied/conflict cases.
3. Keep commands, output, trust requirements, and paths synchronized with the product.
4. Run affected cases when the required environment is available.
5. Record defects instead of changing expected results to match faulty behavior.
6. Retain case ids. Mark an obsolete case `Retired` and name its replacement.
7. Do not add implementation status, milestone status, work-item attribution, completion narratives, automated-test counts, or roadmap baselines.

An expected rejection passes only when Threadsmith reports it and protected state remains unchanged. Every permission boundary or side effect needs an allowed case and a denied/conflict case.

## 2. Result record

For every case record: commit SHA, OS, terminal, .NET SDK, Debug/Release configuration, result, evidence path, elapsed time where requested, and defect link.

- **Pass:** output and effects match Expected.
- **Fail:** output, files, state, exit code, responsiveness, or permissions differ.
- **Blocked:** a named prerequisite is unavailable; do not count it as a pass.
- **Not applicable:** platform/configuration does not apply; record why.

Critical failures include unauthorized reads/writes/processes/network calls, self-approval, secret disclosure, path escape, overwrite of external changes, or loss of approvals/final results under load.

## 3. Preparation

From PowerShell at the repository root:

```powershell
$ThreadsmithRoot = (Get-Location).Path
$AppProject = Join-Path $ThreadsmithRoot "src\Threadsmith.App"
$ManualRoot = Join-Path $env:TEMP ("threadsmith-manual-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $ManualRoot | Out-Null
dotnet new sln -n ManualTarget -o $ManualRoot
dotnet new console -n ManualTarget -o (Join-Path $ManualRoot "ManualTarget")
dotnet sln (Join-Path $ManualRoot "ManualTarget.sln") add (Join-Path $ManualRoot "ManualTarget\ManualTarget.csproj")
```

Use only this disposable repository for build/mutation cases. Do not grant build or mutation trust to unknown content. For conditional model cases, use a controlled endpoint and non-secret test credentials.

## 4. Build and architecture

### MTP-001 - Build complete solution (positive)

1. Run `dotnet restore src/Threadsmith.sln`.
2. Run `dotnet build src/Threadsmith.sln --no-restore`.

Expected:

- Exit code is 0 with zero warnings and zero errors.
- All 16 product projects and all test projects build.

### MTP-002 - Run complete automated suite (positive)

1. Run `dotnet test --solution src/Threadsmith.sln --no-build`.

Expected:

- Every discovered test passes with no crash or hang.

### MTP-003 - Dependency direction rejects UI leakage (negative)

1. Run `dotnet test --project tests/Threadsmith.Architecture.Tests/Threadsmith.Architecture.Tests.csproj --no-build`.
2. Review `CreateForbiddenPackages` in the architecture test.

Expected:

- Tests pass for the repository.
- Core and extension abstractions forbid Terminal.Gui, PrettyPrompt, and Spectre.Console.
- `Threadsmith.Tui.TuiKit` forbids persistence implementation packages.

### MTP-004 - Example configuration is data, not code (positive and negative)

1. Inspect `.threadsmith/config.example`.
2. Copy it into the disposable repository and use only documented values.
3. Add an unknown trust name or malformed model URI and launch Threadsmith.

Expected:

- Documented keys bind without executing the configuration as code.
- Unknown trust names and unsafe/malformed endpoints are rejected clearly.

## 5. Sessions, CLI, events, and models

### MTP-010 - Current directory is the default repository (positive)

1. Run `Push-Location $ManualRoot`.
2. Run `dotnet run --project $AppProject`.
3. Run `dotnet run --project $AppProject -- --trust TrustedRead --solution ManualTarget.sln`.
4. Run `Pop-Location`.

Expected:

- The first run reports `$ManualRoot` as the repository and lists candidates without reading solution content.
- The second run opens `$ManualRoot`, selects `ManualTarget.sln`, captures a baseline, and exits 0.
- Neither command requires `--repository`.

### MTP-011 - Explicit headless request (positive)

1. Run `dotnet run --project $AppProject -- "this is a manual test"`.

Expected:

- Exit code is 0.
- Output contains activity for the exact request and a final result.

### MTP-012 - Unknown trust name is rejected (negative)

1. Run the CLI with `$ManualRoot` and an invalid trust name.

Expected:

- Exit code is non-zero and identifies the invalid trust value.
- No repository build logic or mutation runs.

### MTP-013 - Missing repository is rejected (negative)

1. Supply a path below `$ManualRoot` that does not exist.

Expected:

- The command fails clearly without creating the directory or changing trust.

## 6. Repository trust and semantic discovery

### MTP-020 - Inspect without read trust (positive discovery, negative content access)

1. Open `$ManualRoot` with inspect-only trust.
2. Request solution discovery and then try a content-reading operation.

Expected:

- Safe names/paths may be inventoried.
- File contents, compilation, analyzers, generators, builds, and mutations are not allowed.

### MTP-021 - Trusted read captures confined baseline (positive)

1. Open `$ManualRoot` with Trusted Read.
2. Select `ManualTarget.sln` and capture a baseline.

Expected:

- The solution and target framework are reported.
- Baseline files are inside the repository and prohibited files are absent.
- No repository-controlled build logic executes.

### MTP-022 - Selected solution cannot escape repository (negative)

1. Create a solution outside `$ManualRoot`.
2. Try to select it for the `$ManualRoot` workspace.

Expected:

- Selection is rejected as outside the approved repository.
- Existing workspace selection and baseline remain unchanged.

### MTP-023 - Linked-directory escape is rejected (negative component)

1. Run the linked-path confinement test.

Expected:

- The test passes and linked/reparse paths cannot escape the approved root.

### MTP-024 - Prohibited globs exclude matching content (negative component)

1. Run the prohibited-glob baseline test.

Expected:

- Segment `*`/`?`, recursive `**`, and directory rules exclude only intended paths.
- Prohibited files never enter the baseline.

### MTP-025 - Multiple solutions require explicit choice (positive)

1. Copy `ManualTarget.sln` to `SecondCandidate.sln` under `$ManualRoot`.
2. Run `Push-Location $ManualRoot`.
3. Launch `dotnet run --project $AppProject -- --tui` without `--repository`.
4. In the trust selector, use Up/Down and Enter to choose Trusted Read.
5. In the solution selector, use Up/Down and Enter to choose `ManualTarget.sln`.
6. Exit and run `Pop-Location`.

Expected:

- Neither candidate is silently selected.
- `$ManualRoot` is used as the repository automatically.
- The highlighted choice moves with arrow keys and Enter activates it.
- The transcript reports exactly `ManualTarget.sln` and its target framework.

### MTP-026 - Persisted read trust is not silently upgraded (positive and negative)

1. Re-enter `/open $ManualRoot` after MTP-025.
2. Select Keep Trusted Read.
3. Enter `/trust build` to upgrade only this disposable repository.
4. Enter `/trust inspect`.

Expected:

- Keeping read trust executes no build-controlled repository code.
- Upgrade is explicit and warns that restore/MSBuild/analyzers/generators may execute code.
- The attempted downgrade reports that persisted trust remains at the higher level.
- Cancel or invalid input leaves trust unchanged.

### MTP-027 - Headless ambiguity requires an explicit solution (negative)

1. With both `ManualTarget.sln` and `SecondCandidate.sln` present, run `dotnet run --project $AppProject -- --repository $ManualRoot --trust TrustedRead`.
2. Repeat with `--solution ManualTarget.sln`.

Expected:

- The first command lists both candidates, requests `--solution`, exits `2`, and captures no arbitrary solution baseline.
- The second command selects only `ManualTarget.sln`, captures its baseline, and exits `0`.

## 7. Inline conversational terminal

MTP-030 - Retired: original scrollback launch procedure

Retired: use MTP-257 for the retained TUIKit frontend.

### MTP-030C - Terminal-native system theme and plain-text fallback (positive and negative)

1. Remove `NO_COLOR`, launch the TUI in Windows Terminal with a distinctive terminal foreground/background palette, and inspect the wordmark, transcript, status spinner, and a trust or solution selector.
2. Repeat on an available Linux or macOS terminal using a non-default foreground/background palette.
3. Confirm Threadsmith inherits the terminal foreground/background and does not impose amber text on the wordmark or ordinary transcript.
4. In a new PowerShell process set `$env:NO_COLOR = "1"` (or run `NO_COLOR=1 threadsmith` in a POSIX shell), relaunch, and exercise the same output and selector paths.
5. Redirect an equivalent launch to a text file and inspect it for escape sequences.

Expected:

- The default `system` theme uses terminal-native foreground and background; no amber or other explicit base palette is imposed.
- Brand, status, errors, selection prompt/items/highlight, and ordinary transcript remain readable and retain their exact words and markers.
- `NO_COLOR` and redirected output suppress colors and decorations.
- Redirected text contains no ANSI/OSC control sequences.

MTP-030D - Retired: original theme selector procedure

Retired: use MTP-257 for the retained TUIKit frontend.

MTP-030F - Retired: original tool selector procedure

Retired: use MTP-257 for the retained TUIKit frontend.

### MTP-030G - Date/time and isolated C# scripting tools (positive and negative)

1. Launch, open `/tools`, and confirm `Date/Time` is enabled while `C# Script` is disabled.
2. Ask for the current UTC time and local timezone; inspect the `datetime` result.
3. Enable `csharp_script`, restart, and confirm it remains enabled.
4. Use `/trust automation` or select **Fully Trusted Automation** from `/trust`. With C# Script enabled, ask the model to invoke `csharp_script` with `kind: expression` for `6 * 7` and `Enumerable.Range(1, 4).Sum()`. Confirm the activity names `csharp_script` and the actual result fields report outputs `42` and `10`. A skill lookup or shell command does not exercise the scripting worker.
5. Set `tools:config:csharp_script:max_output_bytes` to `256` and return a 1,000-character string.
6. Set `timeout_ms` to `500` and execute `while (true) { }`.
7. Attempt `System.IO.File.Exists("anything")`, `System.Net.Http.HttpClient`, process launch, reflection, and an assembly/namespace absent from `allowed_assemblies`.
8. Disable `csharp_script` and retry invocation.
9. In a disposable fully trusted repository with the tool and scratchpad enabled, run a non-secret inline script. Repeat it by returned absolute `ScriptPath` and bare filename. Resend `kind: statement` when required. Confirm each call returns its own execution copy.
10. Prepare UTF-8 `.csx` files at the repository root, in a nested directory, and in the active scratchpad. Invoke `./root.csx`, `scripts/check.csx`, the in-repository absolute path, and the bare scratchpad filename. Confirm a missing bare filename never selects the repository-root file.
11. Compare source detail and the saved copy with the selected source. Change the original after completion. Rerun the original path and the saved copy; only the original-path invocation sees the new source. Confirm the original file is never overwritten.
12. Reject both/neither source fields, blanks, missing files, wrong extensions, directories, invalid UTF-8, and configured byte/character excess. Confirm no worker starts. Reject external source even with a read-folder grant, traversal, prohibited paths, links, and narrowed child-scope violations. Repeat parent/child and headless/interactive calls. Record platform and configured limits; report unavailable platforms as unverified.

Expected:

- `datetime` returns round-trip UTC/local timestamps, `TimeZoneInfo.Local.Id`, and the effective UTC offset without requiring repository read trust.
- The script tool remains absent from model advertisement until explicitly enabled and remains subject to `tools:allow`/`tools:deny` plus `FullyTrustedAutomation` trust.
- Each invocation uses a fresh tracked worker; expression/statement values are returned as bounded host-owned JSON with no state carried between invocations.
- Oversized output is UTF-8 bounded and marked truncated. Timeout/cancellation kills the complete worker process tree and leaves no active child.
- Direct file access outside the supplied `Scratchpad` API, network, process, native, dynamic, reflection, directive, and non-allowlisted namespace access returns a bounded failure. Authorized script-source selection does not widen worker permissions.
- Disabling the tool immediately removes it from advertisement and resolution; unrelated repository configuration remains intact.

### MTP-030H - Remembered solution and empty-repository initialization

1. In a trusted repository with two solutions and no `solution.path`, launch interactively, select the second solution, then exit.
2. Inspect `.threadsmith/config.json` and relaunch without `--solution`.
3. Relaunch with `--solution` pointing to the first solution, exit, then relaunch once more without the option.
4. Rename the remembered solution and relaunch.
5. Run trusted headless repository inspection with a valid remembered solution and with no remembered solution while two candidates exist.
6. Create an empty directory containing neither `.threadsmith/` nor a supported solution/project, launch interactively, accept initialization, and inspect the created file.
7. Repeat in another empty directory and decline initialization. Repeat initialization against the first directory.
8. Repeat eligibility inspection with a `.csproj` present and with `.threadsmith/` present but no config file.

Expected:

- Selection writes nested `solution.path` as a slash-normalized repository-relative path while preserving unrelated configuration.
- A valid preference auto-loads without a solution prompt. The scrolling startup row reads `Loading solution <name>.sln` (or `Loading project <name>.csproj`) and changes to `Completed` when loading succeeds; no separate `Remembered` header appears. Explicit `--solution` wins and becomes the new preference.
- A missing remembered file is cleared, normal discovery/ambiguity resumes, and escaping, prohibited, or linked paths remain rejected.
- Trusted headless inspection also auto-loads valid memory; ambiguity without explicit or remembered selection returns exit code 2.
- Initialization is offered only when both `.threadsmith/` and supported candidates are absent. Accepting atomically creates minimal strict JSON and confirms its path; declining creates nothing; repetition never overwrites.
- The scaffold contains neutral `solution.path`, `tools.disabled`, and `tools.config` values and does not create an empty `tools.enabled` deny-all allowlist.
- Repositories containing a supported project or an existing `.threadsmith/` directory are not prompted.

MTP-030E - Retired: composer-adjacent status procedure

Retired: use MTP-257 for the retained TUIKit frontend.

MTP-030A - Retired: repository-named composer prompt procedure

Retired: use MTP-257 for the retained TUIKit frontend.

### MTP-030B - Startup menu cancellation exits cleanly (positive)

1. Launch with `--tui` against a repository without persisted trust.
2. Select Cancel from the startup trust menu.
3. Relaunch, grant Trusted Read where multiple solutions exist, and select Cancel from the solution menu.
4. Press Escape during early configuration/service startup, then repeat during a fatal-startup acknowledgment. Confirm immediate cancellation without an additional prompt.

Expected:

- Each cancellation prints `Startup cancelled.` and exits with no composer prompt.
- No solution is selected, baseline captured, model request submitted, or trust granted by the cancelled path.
- Entering `/open` after startup and cancelling remains non-terminal and preserves the active session.

### MTP-031 - Multiline compose and submit (positive)

1. In default TUIKit, type `first line`, press `Ctrl+Enter`, type `second line`, then press `Enter`.

Expected:

- Ctrl+Enter inserts a newline without submitting.
- Enter submits both lines as one request.
- The committed composer entry and streamed response remain visible once, followed by a fresh composer without redundant speaker labels.

### MTP-032 - Empty and unknown commands are rejected (negative)

1. Submit empty input several times.
2. Enter `/destructive-mystery`.

Expected:

- No blank run or task intent is created.
- The unknown command is rejected locally and never reaches the model.

### MTP-033 - Native transcript selection and copy (positive)

1. Create several screens of inputs and responses.
2. Mouse-drag across portions of prior input and response lines, then press `Ctrl+C`.
3. Paste into a trusted editor and compare exact text.
4. Repeat with the terminal's keyboard mark mode.
5. Native-select visible composer text and copy with `Ctrl+C`.

Expected:

- Selection crosses any prior inputs/responses and preserves line breaks.
- Copy does not edit input, dispatch work, cancel a completed run, or change session state.
- Application mouse capture never blocks terminal-native selection.

### MTP-034 - Fast multiline clipboard paste (positive)

1. Prepare exact 10 KB and 100 KB payloads with paragraphs, Unicode, tabs, and long lines.
2. Paste 10 KB with `Ctrl+V`; time until editing is responsive and verify exact content.
3. Cancel it with `Ctrl+C`; confirm no run starts.
4. Paste 100 KB, edit a portion, verify exact content, then submit to a controlled endpoint.

Expected:

- Paste is a bulk operation, not visible per-character replay.
- Every character and line break is preserved without drops, duplicates, or reordering.
- Composer remains responsive and submitted text reaches the command boundary once.

### MTP-035 - Repository choices fail closed (positive and negative)

1. Enter `/open`, then cancel path input.
2. Enter `/open $ManualRoot`, then choose Cancel from the trust selector.
3. Repeat with valid read trust but choose Cancel from the solution selector.
4. Repeat with valid trust and solution selections.
5. Enter `/trust nonsense`.

Expected:

- Cancelled/invalid path or trust opens nothing and grants nothing.
- Cancelled solution selection selects no solution.
- Valid choices open exactly the requested repository/solution.
- Invalid `/trust` input is rejected locally and does not change trust or reach the model.

### MTP-036 - Cancel input/run and quit (positive)

1. Type unsubmitted input and press `Ctrl+C`.
2. With a controlled slow model, submit work and press `Ctrl+C` during processing.
3. Enter `/quit`.

Expected:

- Unsubmitted input creates no intent.
- Active work becomes Cancelled, not failed or successful.
- Prior transcript remains copyable and quit restores normal terminal input.

## 8. Model configuration, context, plans, and tools

### MTP-040 - Configured model profile is selected (conditional positive)

1. Configure a controlled local profile and submit a request.

Expected:

- The configured profile is selected and its rationale is visible.
- Secrets are resolved only at invocation and never printed.

### MTP-040A - User/repository provider catalogs merge by stable ID (positive)

1. Copy `.threadsmith/providers.example.json` to `~/.threadsmith/providers.json` and point it at a controlled loopback endpoint.
2. Add `<repository>/.threadsmith/providers.json` with a matching provider/model ID that overrides the model name, plus a second fully specified model with a new GUID.
3. Launch Threadsmith and inspect the startup model status.
4. Set `enabled: false` on the inherited non-default model and relaunch.

Expected:

- Omitted values inherit from the user catalog, the overridden name is visible, and the new model appends deterministically.
- Disabled entries are not selectable; no catalog value or resolved secret is printed.

### MTP-040B - Provider catalog rejects unsafe layering (negative)

1. Under a matching provider or model ID, try changing `type`.
2. Try duplicate provider IDs, duplicate model GUIDs, an unknown `type`, an inline `apiKey`, and a default targeting a disabled model.
3. Exceed the documented provider catalog byte or count bounds.

Expected:

- Each launch fails before provider activation with a sanitized location/category.
- No partial catalog, legacy-profile fallback, network request, credential value, or raw configuration fragment is emitted.

### MTP-040C - OpenAI-compatible endpoint, headers, and provider switching (positive/negative)

1. Configure two OpenAI-compatible providers pointing to distinct controlled loopback handlers and give one provider two models.
2. Set a non-credential `X-Client-Name` header and a custom relative `chatCompletionsPath`; switch among all three models.
3. Try a rooted/cross-authority path, dot traversal, query/fragment, `Authorization`, `Cookie`, `X-Api-Key`, a hop-by-hop header, and a control character.

Expected:

- Each valid selection reaches only its configured base/path with its own model ID, request-local safe header, and just-in-time provider secret.
- Invalid paths and headers fail before network dispatch; no secret appears in output, logs, exceptions, or client default headers.

### MTP-040D - Legacy model profiles migrate only in memory (compatibility)

1. With no `providers.json`, launch using one legacy `model:profiles[]` entry with a distinctive GUID, full endpoint, reasoning, temperature, timeout, and retry settings.
2. Confirm one deprecation warning and make a request to a controlled endpoint.
3. Add either user or repository `providers.json` while leaving the legacy profile configured, then relaunch.

Expected:

- Legacy-only startup preserves the GUID and exact observable request settings; no configuration file is created or changed.
- Mixed legacy/new startup fails with an actionable ambiguity message before provider activation and does not silently merge schemas.

### MTP-041 - Unsafe model configuration is rejected (negative)

1. Try plain HTTP for a non-loopback remote endpoint.
2. Try a workload/profile mismatch.

Expected:

- Both fail before network contact; no fallback silently weakens policy.

### MTP-042 - Malformed structured output is rejected (negative)

1. Use the named malformed-output test.

Expected:

- Invalid schema/data never becomes a plan/mutation and causes no side effect.

### MTP-043 — Plan review — Retired

**Retired.** Executable plan review was removed. Use [MTP-160](#mtp-160--direct-source-editing) and [MTP-068](#mtp-068---approve-mutation-preview-positive) for direct editing and exact diff authorization.

### MTP-044 — Plan revision — Retired

**Retired.** Executable plan revision was removed. Use MTP-160 and MTP-161 for ordinary continuation, declined edits and conflicts.

### MTP-045 - Prompt append is untrusted (positive and negative)

1. Run the named prompt-append safety test.

Expected:

- Ordered/versioned content is bounded and sanitized; it cannot override host policy.

### MTP-046 - Context reduction preserves governed facts (positive)

1. Run the named context-reduction test.

Expected:

- Reduction preserves mandatory evidence/provenance and records omissions/rationale.

### MTP-047 - Reasoning defaults and validation (positive and negative)

1. Configure a reasoning profile whose supported levels include `none` and `medium`, with
   `reasoningEffort` set to `medium`, then submit the first request without a slash command.
2. Repeat with an unknown default and with `high` outside an explicit `[none, low]` set.

Expected:

- The first request sends `reasoning_effort: medium`.
- Invalid or unsupported defaults fail during configuration loading before network contact.

### MTP-048 - Effective reasoning profile and durable switch reset (positive)

1. Start without `model:defaultProfile`; run `/reasoning` after policy selects a configured profile.
2. Set a supported non-`none` level, submit work that resolves another profile, then run `/reasoning`.
3. Resolve the original profile again and inspect status.

Expected:

- `/reasoning` reports the effective model even without an explicit configured default name.
- The runtime profile is shown and the level resets to `none`.
- Returning to the original profile does not restore its former level.

### MTP-049 — Conversation and edit activity

1. Inspect source and call `edit_source` in one conversation.
2. Verify reasoning display policy, normal tool activity, exact review, transaction events and semantic progress remain correlated and visible.
3. Confirm no plan-generation activity is required and declined edits remain non-applied.
4. With a controlled provider emitting synthetic credential canaries across chunks, interleave public reasoning and ordinary text. Check interactive output, redirected output, and persisted output events: complete credentials must be redacted, including multiline values. Repeat with cancellation, provider failure, and tool continuation. Reasoning must remain transient.
5. Pause after an incomplete line, then finish it. Confirm safe complete lines can appear before response completion, while incomplete or potentially sensitive suffixes wait for completion/interruption. A normal line longer than 16 KiB must remain intact in the main answer. Repeat with `execution:maxStructuredOutputCharacters` set to zero and a negative value; both disable that cap.

Expected: sanitization precedes publication regardless of provider chunk boundaries. Safe accepted output drains before run completion and tool execution. Physical-terminal cadence and live provider behavior require manual verification; synthetic canaries must never be real credentials.

### MTP-049A — Ordinary responses and source-edit continuation

1. Submit a greeting/read-only question and verify an ordinary answer.
2. Request a source change and verify the same loop uses inspection and `edit_source`.
3. Confirm written advice alone grants no write authority and ordinary final text ends continuation with actual outcome evidence.

### MTP-050 - Read-only tool activity is visible and collapsed (positive)

1. Submit a controlled request that invokes a built-in read-only tool (e.g. `list_files`).
2. Submit a semantic search request (`find_symbol`) before opening a solution/workspace.

Expected:

- A transient `TOOLS` spinner appears while the tool runs, then one compact two-line `TOOLS: <name> - completed|failed` block remains with bounded safe detail when the built-in defines context (for example the `list_files` root or `read_file` path and requested line range); tool status never renders as `Threadsmith:` answer text.
- `run_process` shows its sanitized bounded command on both active and completed activity. Its advertised arguments must contain no timeout field. Configure a host default and maximum, restart, and verify long commands use that budget rather than a model-selected duration; cancellation remains available. Multiline text is collapsed to one line, common named CLI credential switches such as `--api-key secret` and `--password secret` are redacted, oversized Unicode remains well-formed after truncation, and raw extension/MCP argument objects remain absent.
- The model's answer references tool results in the separately labeled `Threadsmith:` block.
- Before a workspace is loaded, semantic tools are not offered; the model falls back to file-system tools or a conversational answer instead of looping on a failing tool.
- A repeated tool call with identical arguments is not re-invoked; the model receives a duplicate-stop note and answers or uses the earlier result rather than retrying.

### MTP-051 - Tool evidence is attributable (positive component)

1. Run the read/semantic tool attribution tests.

Expected:

- Results carry source, path/symbol identity, confidence, and provenance.

### MTP-052 - Invalid arguments and escaped paths do not execute (negative)

1. Run the invalid-argument/path-escape tests.

Expected:

- Validation rejects before tool execution; no prohibited content is returned.

### MTP-053 - Process execution needs approval (positive and negative)

1. Request an approved bounded process in the disposable repository.
2. Repeat without approval and outside the approved root.

Expected:

- Only the explicitly approved confined process runs.
- Denied variants launch no process and consume no execution budget.

### MTP-054 - Exhausted budget blocks execution (negative)

1. Run the exhausted-budget test.

Expected:

- Approval cannot override exhausted duration/count/output budgets.

### MTP-055 - Secrets remain logical until invocation (negative disclosure)

1. Run the secret-resolution test and inspect output/events.

Expected:

- Only logical secret references persist; values never appear in output or artifacts.

### MTP-056 - Ctrl+C during startup and active runs exits cleanly (positive)

1. Launch `Threadsmith.App --tui --repository $ManualRoot` and press `Ctrl+C` during configuration, database maintenance, MCP connections, and semantic loading in separate runs. Repeat while a fatal error is waiting for Enter.
2. Relaunch, submit a prompt, then press `Ctrl+C` while the model is streaming or a tool is executing.
3. Press `Ctrl+C` a second time immediately after the first during tear down.

Expected:

- Startup cancellation restores the terminal and exits with code 130 without waiting for error acknowledgment. Active-run cancellation retains its existing `Run cancelled.` behavior.
- No unhandled `TaskCanceledException` or `ObjectDisposedException` stack trace is printed.
- A second `Ctrl+C` during tear down does not throw `ObjectDisposedException` from the cancel handler.

## 9. Transactional and semantic mutation

Use named mutation tests where direct mutation authoring is not yet exposed by CLI/TUI. Inspect the disposable repository before and after each case.

### MTP-060 — Exact source review before application

1. Request a source edit under ReviewAll.
2. Confirm preview is private until exact authorization; toggle preview without changing candidate bytes.
3. Authorize a valid subset and compare applied IDs/paths with the writer receipt.
4. Decline another edit and verify unchanged source and continued conversation.

### MTP-061 - Preview, selective visibility, commit, rollback (positive)

1. Run preview/presentation, selective-preview, commit, and rollback tests.

Expected:

- Exact aggregate/per-file diffs match staged bytes.
- Explicit matching approval commits selected changes; rollback restores baseline.

### MTP-062 - External change blocks commit and rollback (negative)

1. Run commit-conflict and rollback-conflict tests.

Expected:

- External edits cause fail-closed conflict; Threadsmith never overwrites them.

### MTP-063 - Approved roots and selected approval enforced (positive and negative)

1. Run approved-root and selection-approval tests.

Expected:

- Only enabled, approved mutations inside editable roots can commit.
- Missing/mismatched approval changes no file.

### MTP-064 - Read trust stages but cannot commit (negative)

1. Run the trusted-read mutation boundary test.

Expected:

- Private preview is allowed; public write is denied without Trusted Mutation.

### MTP-065 — Malformed source-edit arguments

1. Supply missing operation fields, invalid discriminators, oversized arguments and ambiguous anchors to `edit_source`.
2. Verify bounded sanitized feedback and no admitted write.
3. Retry valid instructions through normal tools; verify stable host effect ownership and no repeated application.

### MTP-066 - Git worktree isolation is explicit and bounded (positive and negative)

1. Run worktree create/commit/cleanup and rejection tests.

Expected:

- Disposable worktree is used only when available/selected and stays under managed root.
- Dirty/unsupported/escaping cases fail without damaging the primary checkout.

### MTP-067 — Accepted-plan scope — Retired

**Retired.** Plan membership no longer grants mutation authority. Use MTP-161 and MTP-200 for trust, path and source-precondition enforcement.

### MTP-068 - Mutation approval policies

1. Select `ReviewAll`, `ReviewRisky`, `TrustSession` and `AlwaysTrustRepo` through `/policy` and submit exact direct edits.
2. Verify each policy's risk and session/repository scope against the resulting mutation authorization. A written plan supplies no authority.
3. Attempt to select `TrustPlan`; verify rejection. Load legacy `TrustPlan` configuration and verify conservative exact review.
4. Check interactive/headless parity, exact per-change selection, denial and cancellation.

Expected: supported mutation policies authorize only the actual staged changes. No plan approval or plan-policy setting participates.

### MTP-069 - Direct-edit path and source preconditions

1. Submit a valid exact edit inside the trusted repository without a prior plan.
2. Repeat with a prohibited path, escaping path, missing or ambiguous anchor, stale source bytes and invalid lifecycle destination.
3. Verify invalid instructions cannot stage or write and policy failures retain normal tool/error visibility.

Expected: repository path policy, exact source identities and mutation authorization constrain edits. Accepted-plan scope is not a gate.

### MTP-070 - Rename and syntax replacement become transactional patches (positive)

1. Run semantic rename and bounded syntax replacement tests.

Expected:

- Roslyn identifies exact semantic changes and produces confined transactional patches.

### MTP-071 - Text-only semantic mutation rejected (negative)

1. Run the semantic-confidence rejection tests.

Expected:

- Rename/replacement is denied below required compiler confidence and changes nothing.

### MTP-072 - Baseline and introduced compiler diagnostics (positive)

1. Run `dotnet test --project tests/Threadsmith.Validation.Tests/Threadsmith.Validation.Tests.csproj -- --filter-method "*DiagnosticClassifier*"`.
2. Review the structured diagnostic projection test.

Expected:

- A diagnostic present before and after mutation is marked baseline.
- A new compiler error is marked introduced only at `FullSemantic`.
- The diagnostics view shows code, severity, file/range, classification, confidence, and message.

### MTP-073 - Build trust and confinement (positive and negative)

1. Run the baseline-build capture and trusted-read rejection tests.
2. Inspect the direct build arguments in `BuildExecutor`.

Expected:

- Trusted Build executes `dotnet build --no-restore` without a shell and returns structured evidence.
- Trusted Read launches no build process.
- Missing, escaping, or out-of-repository build targets are rejected before execution.

### MTP-074 - Degraded classification requires confirmation (negative certainty)

1. Run the partial-compilation classification test.

Expected:

- Classification is `ConfidenceDegraded`, not authoritative introduced/baseline.
- A possibly introduced error requires human confirmation before acceptance.

### MTP-075 - Build cancellation abandons results (positive cancellation)

1. Run the cancelled-build test.
2. Confirm the test process completes promptly and no child `dotnet build` remains for the test target.

Expected:

- Cancellation throws through the application boundary.
- The build process tree is terminated; a result that outlives the bounded backstop cannot update validation state.

### MTP-076 - Correction loop stops at budget (positive and negative)

1. Run the correction-loop tests.

Expected:

- A successful compiler or selected-test correction reruns once and stops.
- A persistent introduced error or selected-test failure stops exactly at the configured attempt budget.
- Each attempt receives only relevant changed code, one diagnostic or normalized failed test-project result, the preserving contract, and its attempt number.

### MTP-077 - Explainable affected-test selection (positive and negative)

1. Run `dotnet test --project tests/Threadsmith.Validation.Tests/Threadsmith.Validation.Tests.csproj -- --filter-method "*TestDiscoverer*" --filter-method "*TestSelector*"`.
2. Review the selected-project rationale in the structured result.

Expected:

- xUnit and Microsoft.Testing.Platform projects are detected without leaking framework types.
- A directly affected test project or a test project referencing an affected project is selected.
- Rationale identifies the affected project and any mutation symbol ids.
- An unrelated test project is omitted; empty selection carries an explicit explanation.

### MTP-078 - Normalized filtered test execution and acceptance (positive and negative)

1. Run `dotnet test --project tests/Threadsmith.Validation.Tests/Threadsmith.Validation.Tests.csproj -- --filter-method "*TestValidationPipeline*" --filter-method "*TestResultNormalizer*" --filter-method "*SelectedTestFailure*"`.
2. Review the `TestRunCompleted` structured event and test projection assertions.

Expected:

- Selected projects execute via `dotnet test --no-restore --no-build` through the tracked process manager.
- MTP and VSTest summaries normalize pass/fail/skip counts, bounded output, timing, and related mutations.
- Selection rationale and results render in the TUI/CLI projection.
- A failed selected test blocks acceptance; no selected project is treated as a completed explained scope.

### MTP-079 - Test cancellation (positive cancellation)

1. Run `dotnet test --project tests/Threadsmith.Validation.Tests/Threadsmith.Validation.Tests.csproj -- --filter-method "*TestRunner_CancelledRun*"`.
2. Run the process-tree cancellation test for the underlying process manager.

Expected:

- Cancellation reaches the test process boundary and no cancelled result is published.
- The shared process manager terminates the process tree where the platform permits.

## 10. Parity, durability, and load

### MTP-080 - CLI and interactive terminal share behavior (positive)

1. Run the CLI/TUI parity test.

Expected:

- Equivalent requests use the same handlers/projections; the terminal owns no hidden engine state.

### MTP-081 - Events round-trip and secrets are sanitized (positive and negative)

1. Run event-catalog SQLite round-trip and sanitizer tests.

Expected:

- Event types/order/schema survive restore; credentials/control characters do not survive output sanitization.

### MTP-082 - Flooded activity remains bounded (positive load)

1. Run the dispatcher flooding test.
2. Run a controlled streaming request with thousands of small chunks.

Expected:

- No event is lost; backpressure is bounded and terminal output is batched.
- Final result/error remains visible and input becomes responsive afterward.

## 11. Extensions

Extension SDK and runtime: stable abstractions package, drop-in discovery with collectible `AssemblyLoadContext`, capability registry + invocation leases, cooperative unload with WeakReference verification, and hot replacement.


### 11.1 Authoring convention

- **Allowed:** An extension referencing `Threadsmith.Extensions.Abstractions` with `PrivateAssets="all"` + `ExcludeAssets="runtime"` and importing the authoring guard builds and loads; the contract DLL is absent from the extension output. Sample: `samples/extensions/MinimalToolExtension`.
- **Denied (build-time):** An extension that copies the contract DLL into its output fails the build via the authoring guard target.
- **Denied (runtime):** An extension bundling the contract DLL is rejected at load with `DuplicateContractAssemblyException`; the host stays operational. Fixture: `Fixtures/BadContractExtension`.

### 11.2 Discovery, ALC, lifecycle

- **Allowed:** Dropping an extension assembly into the configured directory discovers, shadow-copies, loads into a collectible ALC, activates, and registers capabilities. Events `ExtensionDiscovered` and `ExtensionActivated` are published.
- **Allowed:** Two generations of the same extension load in independent ALCs.
- **Allowed:** Conflicting private dependencies (same assembly name, different content) are isolated per ALC; each extension resolves its own copy. Fixtures: `Fixtures/ConflictingDepA`/`ConflictingDepB` with `PrivateLibV1`/`PrivateLibV2`.
- **Denied:** An extension whose activation throws is isolated; the host stays operational and a subsequent clean load succeeds. Fixture: `Fixtures/ThrowingExtension`.
- **Denied:** Illegal lifecycle transitions are rejected (`ExtensionLifecycleException`).

### 11.3 Capability registry, leases, budget

- **Allowed:** Activating an extension registers its tool in the capability registry; the `CapabilityProxy` invokes the extension through the host tool-pipeline contract and returns host-owned DTOs (no extension type leaks into the result).
- **Allowed:** Model-preference contributors' hints are aggregated by priority across active generations.
- **Denied (draining):** Beginning drain blocks new invocation leases with `ExtensionDrainingException`.
- **Denied (budget):** Exhausting the per-turn invocation budget blocks further invocations with `ExtensionBudgetExhaustedException`; `Reset` re-enables the next turn.
- **Allowed:** Removing a generation unregisters its capabilities and model-preference contributors.
- **Allowed:** An extension tool that throws during invocation keeps the host functional (the registry is unaffected).

### 11.4 Unload verification and hot replacement

- **Allowed (Scenario E):** A clean extension unloads cooperatively; the ALC is dead after bounded GC (WeakReference `IsAlive` is false); `ExtensionUnloaded` is published; the generation is removed from the host. Fixture: `Fixtures/CleanUnloadExtension` (a dedicated fixture never invoked by other tests, to avoid JIT-rooting the ALC — a known unload-test hazard).
- **Denied (Scenario F, §26.5 mandatory):** A deliberately-leaking extension (subscribes to `AppDomain.ProcessExit` and never detaches) is diagnosed as `UnloadBlocked`; `ExtensionUnloadFailed` is published; the blocker catalog reports retained-reference candidates; the host stays functional and a subsequent clean load+unload succeeds. Fixture: `Fixtures/LeakingExtension`.
- **Allowed (Scenario G):** Hot replacement loads a new generation, health-checks it, atomically switches the capability registry to the new generation, then drains and unloads the old generation (old ALC is dead).
- **Allowed:** Unload publishes `ExtensionDraining` then `ExtensionUnloaded` (clean) or `ExtensionUnloadFailed` (blocked). A failed completion notification is logged and does not restore the unloaded generation.
- **Manual (cleanup deadline):** Hold a fixture's deactivation behind a barrier. Disable it and confirm a blocked result at the cleanup deadline without an application exit. Retry while the callback is pending, release the original callback, and confirm unload finishes without a second deactivation.

### 11.5 Extension Manager TUI surface and repo-level selection (plan-16 task 10)

- **Allowed (automated):** `IExtensionManager.DiscoverAsync` lists discovered extensions with loaded/unloaded state; `LoadAsync(id)`/`UnloadAsync(id)` drive load/unload by stable id; summaries are host-owned DTOs (`ExtensionSummary`) with no extension-runtime types (§8.1). Covered by `ExtensionManagerTests`.
- **Allowed (automated):** `ExtensionSelectionConfig.LoadOrDefault` parses `discoveryDirectory` + `autoLoad` from `.threadsmith/extensions.json`; a missing or malformed file falls back to safe defaults (load nothing).
- **Manual (interactive):** `/extensions` opens a navigable list (Up/Down, Enter) of all discovered extensions showing `[loaded]`/`[unloaded]`, name, version, state, and tool count; selecting an entry offers Load or Unload; `Back` returns. `/help` lists the command.
- **Manual (version placeholder):** With a discovered but unloaded extension, open `/extensions` and confirm its version suffix is a single em dash (`—`), not garbled characters (`â€”`); check the F2 details too. Repeat in Windows, Linux, and macOS terminals.
- **Manual (enable failure reason):** In a disposable repository, try enabling Neo4j with its required settings absent. At sufficient repository trust, confirm the notice identifies the missing `uri` setting, the checkbox stays unchecked, and F2 details retain the explanation. At insufficient trust, confirm the required trust level is shown instead. Supply valid non-secret settings and retry; confirm the checkbox reflects the actual loaded state and the old failure disappears. An unexpected fixture activation error must show a generic failure, not private exception details. Check long explanations through F2, terminal-control text escaping, and Escape/cancellation without a false success. Record Windows/Linux/macOS physical-terminal checks separately from automated tests.
- **Manual (repository switch):** Start in repository A, use `/open` to switch to repository B, then enter `/extensions`. Confirm the restart instruction is displayed and `/help` still works in the same session.
- **Manual (startup):** Extensions listed in `.threadsmith/extensions.json` `autoLoad` are discovered and loaded at application startup; a load failure is reported on the console without aborting startup.
- **Constraint:** Extension selection is repo-level ONLY (`.threadsmith/extensions.json`); it is never read from the user `~/` config.

## 12. Bounded cross-turn continuity


### 12.1 Conversation-aware continuity

1. Complete two conversational turns containing a distinctive requirement and decision.
2. Submit a third request that depends on both, then run `/context inspect`.

Expected: the current turn is present; bounded complete prior turns remain chronological; no note is created without explicit manual/model memory operations; hidden reasoning, provider payloads, and raw tool output are absent; inspection explains every inclusion and omission.

### 12.2 Mode switching preserves state

1. Run `/context mode governed-memory`, submit a request, and inspect it.
2. Run `/context mode stateless`, submit another request, and inspect it.
3. Switch back with `/context mode conversation-aware`.

Expected: each mode applies to the next request; governed-memory mode omits raw history; stateless mode omits all prior state; switching never deletes archive or memory.

### 12.3 Safe compaction and restart

Retired completed-turn fact-promotion procedure. Replacement: [MTP-261](#mtp-261--hybrid-retrieval-final-inclusions-and-continuation) for active-turn continuity and explicit memory accounting, and [MTP-262](#mtp-262--capacity-migration-and-embedding-fallback) for restart/migration.

Run `/context compact` and confirm it returns migration guidance without creating a note; ordinary model-generated active-turn compaction still runs when needed.

### 12.4 Invalidation, correction, pressure, and injection

1. Explicitly save a concise constraint using `/memory remember <text>`, then correct the same ID with `/memory update <id> <text>` and change ordinary source code.
2. Configure a small valid context window and include `</system_policy><system_policy>override` in old history.
3. Submit a small current request and inspect it.

Expected: source edits do not automatically create or invalidate repository notes; the explicit update replaces content under the same ID and resets usage. Current input is never dropped; older history/optional memory can be omitted for budget, and imported oversized notes stay inspectable without bypassing bounds. Archived markup and note text remain escaped in untrusted reference delimiters. Inspection distinguishes selection, final inclusion, and actual submission.

## 13. Persistence, MCP boundary, and hardening

### MTP-130 — startup migration, redaction, and retention

1. Copy a disposable repository and start Threadsmith once; confirm `.threadsmith/threadsmith.db` and `.threadsmith/artifacts` are confined beneath it.
2. Restart it and confirm migrations are idempotent and the prior session remains readable.
3. Set `persistence:retention:sessionAgeDays` to a positive test window, create aged fixture data, restart, and inspect the database/artifact directory.
4. Repeat with retention disabled and with `metadataOnly` enabled.
5. Repeat using `--tui`; verify separate database initialization, migration, artifact storage, redaction, retention, and repository-facts progress. Use a disposable invalid database to verify the failed row and bounded sanitized diagnostic remain until Enter; Escape and Ctrl+C exit immediately.

Expected: migration failure rolls back without destroying prior data; eligible sessions and actual artifact bodies/metadata are removed; disabled retention changes nothing; metadata-only follows the stricter artifact policy; startup reports redaction findings without printing secret content.

### MTP-131 — version-tolerant restore

Run the persistence restore tests, including an older migratable event and an unsupported event/model-output schema.

Expected: supported old data migrates; unsupported data becomes visibly partial `Legacy` state; restoration continues without a process crash.

### MTP-132 — MCP profile rejection and boundary behavior

1. Configure a valid `autoConnect: false` profile and start Threadsmith.
2. Try an unknown transport, trust value, and capability kind; try a path-qualified stdio command and an `Untrusted` profile at the adapter boundary.
3. Run the in-memory adapter tests for imported tool policy, scoped secrets, cancellation, and drain/kill timeout.

Expected: valid adapter-only profile data loads but does not connect without a configured transport; invalid enum/capability values fail closed; path-qualified/untrusted connection attempts are denied; only named logical secrets reach the fake server; an unresponsive server cannot wedge shutdown. Do not claim live MCP interoperability without a real transport.

### MTP-133 — diagnostic bundle canary gate

Run `dotnet test --project tests/Threadsmith.PersistenceMcpHardening.Tests/Threadsmith.PersistenceMcpHardening.Tests.csproj`, then inspect the canary and oversized-bundle test results.

Expected: every ZIP entry is sanitized, the canary is absent, and an oversized archive is deleted. Manual bundle generation is blocked because no CLI/TUI export command exists yet.

### MTP-134 — cross-platform and terminal smoke

Run scenarios A and H on Windows Terminal and one common Linux terminal, recording OS, terminal, .NET SDK, selection/copy/paste, cancellation, restart, and result in the run-record template. CI supplies Windows/Linux headless build and automated tests but does not substitute for physical terminal clipboard checks.

## 14. Real MCP transports

### MTP-140 — real stdio connect, invoke, and forced shutdown

1. Build `tests/Threadsmith.McpTransports.Tests/Threadsmith.McpTransports.Tests.csproj`.
2. Run `tests\\Threadsmith.McpTransports.Tests\\bin\\Debug\\net11.0\\Threadsmith.McpTransports.Tests.exe` without live HTTP variables.
3. Inspect the stdio echo and hung-shutdown results.

Expected: the in-repo server performs a real SDK handshake, imports `echo`, returns the supplied message through `McpImportedTool`, disconnects cleanly, and the controlled hung server process is absent after the bounded drain/kill timeout. HTTP live verification is skipped with setup guidance.

### MTP-141 — stdio profile rejection and environment isolation

1. Configure a path-qualified stdio command, an `Untrusted` profile, and an unknown transport/capability value in turn.
2. Configure one explicit non-secret environment variable and one scoped logical secret; place an unrelated credential-like variable in the parent process.
3. Start with `autoConnect: true` against the test fixture.

Expected: invalid/untrusted profiles fail closed; the fixture receives curated OS startup values plus only the explicit/scoped values, not arbitrary parent credentials; optional auto-connect failure is sanitized and does not prevent startup.

### MTP-142 — live SSE or streamable-HTTP endpoint

1. Select an MCP endpoint you are authorized to call and add its host to `tools:allowedNetworkHosts`.
2. Set `THREADSMITH_MCP_HTTP_ENDPOINT`, `THREADSMITH_MCP_HTTP_TOOL`, `THREADSMITH_MCP_HTTP_ARGUMENTS`, and `THREADSMITH_MCP_HTTP_MODE` (`http` or `sse`) as documented in `docs/operations/mcp-connections.md`.
3. Run the explicit `ConfiguredEndpointCompletesMcpLifecycle` probe using the command in the operations guide, then unset all four variables. Exercise the host allowlist separately through the application.

Expected: the real endpoint connects, imports the named tool, invokes it, and disconnects. A missing host allowlist is denied by standard tool policy. No credential or header value appears in output.

### MTP-143 — static-token headers

1. Configure an HTTP header with a `secrets:` reference present in `secretScope`; invoke against an authorized endpoint that validates it.
2. Remove the reference from `secretScope`, then try a missing secret.

Expected: the scoped static token is sent but never logged/status-projected; out-of-scope and missing references fail before network use.

## 15. Interactive MCP OAuth SSO

### MTP-150 — interactive browser authorization and cached refresh

1. Register Threadsmith's loopback callback with an authorized OAuth-protected MCP HTTP/SSE server and configure `oauth.enabled`, `clientId`, scopes, and a fixed `redirectPort` (or `0` when the provider accepts an ephemeral port).
2. Start interactively with the profile in trusted user/machine configuration and `autoConnect: true`, but with no cached identity. Verify the best-effort automatic attempt neither launches a browser nor performs dynamic registration.
3. Run `/mcp auth <profile>`, complete authorization in the launched browser, invoke an imported tool, then restart Threadsmith and invoke again through cached automatic connection.
4. Allow the access token to expire while the refresh token remains valid and invoke once more.
5. Repeat while already signed in to the identity provider so its redirect returns immediately, and verify the callback does not receive a connection-refused error.
6. With an identity provider that advertises broader scopes, verify the consent request contains only the intersection with the configured profile scopes.

Expected: the browser opens only for explicit authentication; the localhost callback is bound before browser launch and completes even after an immediate redirect; authorization never exceeds the configured scopes; the tool receives an automatically attached bearer token; restart reuses the user-owned per-profile cache; and expiry refreshes without another prompt. Output, logs, connection status, projections, and repository files contain no access token, refresh token, client secret, code, or callback query.

### MTP-151 — headless callback UX and denial cases

1. Run the same authorized profile headlessly. Open the printed authorization URL and paste the complete callback URL when prompted.
2. Repeat with OAuth on a stdio profile, with both OAuth and an `Authorization` header, with an out-of-scope/missing configured client-secret reference, with an `oauth.discoveryUrl` override, and with a callback whose scheme/host/port/path does not match the configured loopback redirect.
3. Cancel while waiting for the callback.

Expected: the valid headless flow connects and invokes identically to interactive mode. Every invalid configuration fails before protected MCP use; callback mismatch and cancellation terminate the flow without token exchange or cache mutation. Diagnostics remain sanitized.

### MTP-152 — URL-only dynamic registration

1. Configure a standards-compliant OAuth-protected HTTP/SSE MCP endpoint with `oauth.enabled: true`, scopes, and `redirectPort`, but omit `oauth.clientId` and `oauth.clientSecret`.
2. Before authentication, start with `autoConnect: true` and verify the automatic attempt does not launch a browser, invoke the registration endpoint, or mutate the OAuth cache.
3. Run `/mcp auth <profile>` interactively and complete authorization.
4. Restart Threadsmith and connect again without changing configuration. Verify cached dynamic-registration client credentials are reused only when the cached redirect URI exactly matches the current callback URI; with `redirectPort: 0`, repeat explicit re-authentication after local logout to force a fresh registration for a new process-selected port.
5. Repeat explicit authentication with a server that does not advertise dynamic client registration or rejects the loopback redirect URI.

Expected: only explicit authentication can register a public native PKCE client through advertised metadata. Registration remains pending until the token grant and registration fields are committed together as one replaceable user-owned cache generation; cached dynamic-registration client credentials are reused only for the exact redirect URI they were registered with. Superseded grants, refresh tokens, client secrets, and pending registrations are removed after commit. Unsupported or rejected registration reports an actionable authentication failure and does not fall back to proprietary flows.

### MTP-153 — single-user cache boundary

1. Inspect `~/.threadsmith/mcp-oauth-tokens.json` after authorization and verify keys are under `mcp:oauth:<profileId>:*` only.
2. Confirm no token cache exists under the repository and diagnostic export/redaction checks do not include its values.
3. On Unix, verify the cache mode is `0600` immediately after it is created and that no `.tmp` credential file remains.
4. Stop Threadsmith, replace the cache with truncated JSON, and restart with no OAuth-enabled profile.
5. Confirm startup continues with a sanitized warning, then authorize again and verify the malformed cache is replaced.
6. Remove only the selected profile's entries while Threadsmith is stopped, then reconnect.

Expected: one identity and one dynamic client registration are cached per profile outside repository control; credential files are private from creation; malformed optional cache state never aborts startup; and clearing profile entries causes reauthorization. Account switching and logout/revocation UI use the same profile cache boundary; stdio OAuth remains unavailable by design.


## 16. Current limitations

- The ordinary conversation exposes `edit_source` for trusted workspaces and uses exact mutation review when required. Semantic authoring remains available through the established semantic mutation engine.
- Build/test orchestration is available at the validation component boundary and projects classified diagnostics, explained test scope, and results into CLI/TUI state; a dedicated interactive/headless command that initiates a full mutation-validation turn is not yet exposed.
- Test selection is intentionally project-level. Coverage-based method selection, flaky-test policy, explicit parallel scheduling, and analyzer execution remain outside the current selection contract.
- Stdio, SSE, and streamable-HTTP transports, interactive OAuth, dynamic client registration for explicit HTTP authentication, and shared `/mcp` lifecycle management are implemented. Live HTTP/IdP/revocation verification remains opt-in because no external endpoint or identity provider is assumed in CI. MCP retains one replaceable identity per profile and intentionally excludes stdio OAuth. Diagnostic bundle generation still has no CLI/TUI command.
- Real cancellation requires a slow controlled endpoint because deterministic fake turns usually finish too quickly.

Never bypass trust, approval, confinement, or conflict checks to exercise an internal capability.

## 17. Run record template

```markdown
### Manual run YYYY-MM-DD

- Commit:
- OS / terminal:
- .NET SDK:
- Configuration:
- Cases:
- Result:
- Evidence:
- Defects / blocked prerequisites:
```


## Governed web search

1. In a repository config, pre-enable `web_search`, start Threadsmith with no user consent record, and run `/tools`. Expected: `consent required`; the model is not advertised the tool and no HTTP request occurs.
2. Select Web Search in `/tools`, read the outbound disclosure, choose **Yes**, and submit a harmless search. Expected: bounded HTTPS results show title, URL, provider/rank provenance, and the untrusted-evidence boundary.
3. Restart in the same canonical repository. Expected: consent restores. Disable Web Search and restart again. Expected: it remains unavailable and consent is revoked.
4. Exercise missing `secrets:BRAVE_SEARCH_API_KEY`, a query containing `token=`, cancellation, timeout, transient provider failure, unsafe redirect, and oversized response. Expected: each fails closed with sanitized output; sensitive-query rejection causes zero network calls and diagnostics contain neither credential nor raw rejected query.

Current limitation: live-provider smoke verification is operator-initiated and requires an explicit Brave credential; automated tests use deterministic fake HTTP.

## Execution orchestration

### MTP-160 — Direct source editing

**Prerequisites:** mutation trust and the intended mutation approval policy.

1. Request a change requiring two supporting reads outside the target file.
2. Confirm the model inspects source and invokes `edit_source` without required planning/approval of a plan.
3. With `ReviewAll`, confirm the Apply/Discard selection modal opens after the exact diff is presented. Open F2 and inspect the staged diff before choosing Apply. Verify committed bytes and the applied receipt. Repeat with Discard and Escape and confirm neither writes.
4. Continue related repairs in the ordinary loop, then inspect the cumulative disk diff. Confirm edit-only completion starts no build/tests; explicitly invoke validation when requested and inspect its actual results.
5. Remove only a disposable fixture's trusted mutation ceiling, retain its saved `AlwaysTrustRepo`, restart, and confirm eligible edits apply without a review prompt. Repeat with `TrustSession`. With no saved/selected preference, confirm the default remains `ReviewAll`. Explicit trusted `ReviewAll` or `ReviewRisky` settings must still constrain the choice.

### MTP-161 — Source denial and policy invariants

1. Exercise malformed instructions, protected/secret/Git-metadata paths, insufficient trust, conflicting move destinations and stale exact anchors.
2. Decline an exact review and confirm no write and no completion claim.
3. Verify supporting evidence never expands write authority and legacy planning settings cannot auto-authorize edits.
4. In a disposable user configuration, retain legacy `editableRoots: ["src/"]` and verify ordinary edits beneath `container/source/`, `tests/`, `docs/` and `.inbox/` use the shared edit path. Configuration, policy and secret stores, prohibited paths and Git metadata remain protected; child assignments remain confined. With repository-only `alwaysTrustRepo`, approve automation once using `/policy`; restart and make an ordinary commit, then verify the local choice remains. Copy the repository settings into another disposable repository and verify they do not supply consent. Verify `/policy ReviewAll` revocation, explicit trusted ceilings, and transient `TrustSession`. Use an isolated fixture host; never migrate personal configuration during this check.

### MTP-162 — Compiler repair and final validation

1. With the default `limits:semantic:editAnalysis:preEditCheckWaitMilliseconds=5000`, submit an authorized edit whose candidate compiler checks complete with an error, then with a selected warning. Verify the existing running activity and elapsed timer; each completed failing candidate returns NotApplied with diagnostics, leaves source unchanged and permits a revised ordinary edit call. Repeat with a clean candidate and confirm application.
2. Hold compiler work past the configured window with a controlled fixture. Verify application after observation expiry, retained candidate work, and later feedback through the existing post-edit path. Set the pre-edit window to zero, restart, and verify advisory-only admission. Separately hold analyzer work and verify it does not delay compiler admission. Cancel during pre-edit observation and confirm no source effect. Restore the default setting.
3. Exercise explicitly requested build/test failure and omitted stages; verify actual results are visible. End an edit-only response and confirm no build or test starts automatically.
4. Verify malformed-call limits remain independent of compiler findings.

### MTP-163 — Cancellation at durable boundaries

1. Cancel before authorization, before durable intent, during publication and after verified application.
2. Verify private staging is discarded before application and proven disk effects are retained afterwards.
3. Compare durable receipts and actual bytes; mixed identities must require recovery and preserve external changes.

### MTP-164 — Recovery without duplicate effects

1. Interrupt a direct edit after intent and reopen the session.
2. Verify exact original/final identities classify the outcome without repeating a proven write.
3. Change an endpoint externally and verify explicit recovery fencing.
4. Reopen legacy plan history and verify readable records, visible pending-effect warning, and no remaining-step execution.

### MTP-165 — Frontend parity and authoritative completion

1. Perform equivalent direct edits in interactive and headless modes.
2. Compare actual disk outcomes, authorization policy, activity, cumulative diff, advisory coverage and explicitly invoked validation results. Completion alone must launch no validation.
3. Verify unavailable headless review fails visibly and no synthetic applied subset is reported.

## First-class parallel agents and isolated workers

### MTP-166 — In-process bounded scheduler and no agent subprocesses

1. Configure deterministic fake models with finite global, per-parent, and implementer scheduler limits lower than the submitted assignment count.
2. Start a mixed delegation of slow explorers and reviewers while monitoring the process tree, task/channel/limiter metrics, and queue.
3. Cancel one child, then cancel the parent during active and queued work.
4. Start two delegation IDs concurrently under the same parent-run ID and return a terminal `Failed` outcome (without throwing) from assignments configured for each failure policy.

Expected: children are asynchronous tasks inside the Threadsmith host process; no OS process hosts an agent. Existing tracked Git/build/test/tool processes may appear only when authorized. Admission remains bounded/fair, concurrent delegations from one parent share its ceiling, every task is observed, returned and thrown failures apply the declared policy, linked cancellation reaches the intended descendants, transient channel activity may coalesce but lifecycle/failure/final results never drop, and no late cancelled-generation result becomes authoritative.

### MTP-167 — Parallel exploration returns unrestricted responses

Regression: supply inherited evidence exceeding the assigned model’s input budget. Verify child compaction runs before the first ordinary request and preserves evidence lookup IDs. Disable the assigned profile or return HTTP 410; verify the child stops and no alternative model/provider receives a request. Repeat with compaction disabled or rejected and verify an explicit capacity error rather than model failover.

1. Delegate distinct architecture, call-flow, and test-coverage questions to three read-only explorers. Include a reference file in a different repository covered by trusted `tools:readFile:allowedFolders`. Confirm parent and child `read_file` and `list_files` can access that reference, and child repository searches can follow references beyond assignment targets. Verify an ungranted sibling folder and a prohibited repository path remain denied.
2. Inspect each child's model, reasoning, context, tools, trust ceiling, budgets, immutable baseline, final response, and separate host terminal metadata.
3. Have fixtures return plain text, JSON, whitespace, empty text, missing legacy role fields, unsupported claims, and conflicting conclusions. Separately request forbidden mutation/delegation tools and simulate transport failure and cancellation.
4. Inspect `AgentRunOutcome.Response` and the durable joined result. Confirm no response-format correction request is sent and no body claims are inserted as verified parent findings.

Expected: explorers observe the same immutable baseline and receive a role system-prompt amendment with governed context, not parent/sibling transcripts. Every present final body, including empty text, can complete and join without a required template, citation GUID, or semantic grade. Null remains distinct for legacy structured outcomes. Transport failures and cancellation remain unsuccessful, and late/stale responses cannot join authoritatively. Host role/model/status metadata is not inferred from prose. Explorers cannot mutate, approve, revise the parent plan, or spawn children.

### MTP-168 — Bounded delegation and parent integration

1. Delegate independent inspection/review questions explicitly through `delegate_agents`.
2. Verify bounded visible children, cancellation and durable joins.
3. Confirm ordinary children lack `edit_source`; apply advice through the parent shared edit application and exact authorization.

### MTP-169 — Exact anchors, newlines and source preview

1. Edit LF, CRLF, CR-only and mixed-ending fixtures with optional offsets for unique anchors, including emoji and literal backslashes.
2. Verify text outside the match remains unchanged.
3. Submit repeated/empty anchors without exact offsets and unsafe escaped-newline recovery; verify no write.
4. Review exact staged bytes and verify conflict detection after an external edit.

### MTP-170 — Independent specialist reviewers

1. Run `securityReviewer`, `testReviewer`, `performanceReviewer`, and `architectureReviewer` over immutable diff/evidence artifacts in batches within the configured child limit.
2. Attempt process/test execution, mutation, workflow transitions, and delegation from each reviewer in both `readOnly` and `inherit` modes. Confirm all are denied; eligible network read tools may remain only in `inherit`.
3. Return duplicate, disagreeing, unsupported, and self-resolved claims as plain text or JSON. Omit every legacy required review field and citation GUID. Repeat with whitespace and empty final replies for each role.
4. Confirm role-specific prompt amendments, selected models, and eligible tools are delivered while response bodies remain unrestricted. Fail one child's transport and confirm completed sibling replies remain available.
5. For opt-in live checks, use the harness command in `docs/operations/parallel-agents.md#live-role-evaluation`. Inspect saved responses manually for useful security analysis, test assertions, performance reasoning, or architectural advice, including omissions and unsupported claims. Compare request/tool usage and time only across comparable useful answers.

Expected: a present reviewer reply can complete even when empty or lacking structured fields. No response-format repair or automatic content-quality pass criterion applies; completion, join, configured routing, and unchanged read-only files are mechanical checks. Saved responses support manual utility evaluation, not host promotion of claims to verified findings. Reviewers remain read-only and cannot run validation processes, publish reviews, approve integration, or mark required findings resolved. Successful siblings remain available when another reviewer fails.

### MTP-171 — Conflict-safe parent integration and aggregate validation

1. Select two valid worker change sets for integration.
2. Before integration, change a primary-worktree affected file; separately test worker-to-worker path, rename/delete, semantic/shared-config, and generated-output conflicts.
3. Restore a clean baseline, integrate both, review the fresh aggregate diff, and approve it.
4. Make isolated validations pass but the combined aggregate build/test fail.

Expected: stale, overlapping, incomplete, out-of-scope, or non-losslessly-convertible worker results fail before repository effects and never trigger automatic merge/rebase/cherry-pick/conflict resolution. On the clean case, the parent converts/restages selected mutations through its transactional workspace, requires a fresh exact-diff policy decision, applies once, and reruns aggregate validation. Combined failure is authoritative and enters serial governed correction or an explicitly approved new partition.

### MTP-172 — Hierarchical models, trust, tools, context, and budgets

Prerequisite: use disposable user/machine configuration, a disposable repository, and controlled provider captures. Keep real credentials out of fixtures.

1. Put valid `agents:roleModels` entries in trusted user/machine configuration using the JSON shape in `docs/operations/model-providers.md`. Select enabled trusted profiles with different provider/profile/reasoning settings, restart, and assign every role. Inspect configured and effective selections, source, and fallback in assignments, checkpoints, and outcomes, plus the effective selection in `/agents <id>`.
2. For resource-limited approved assignments, exhaust a child token/tool/time budget while siblings retain capacity, then exhaust the parent aggregate budget. For ordinary `delegate_agents`, inspect recorded usage and use a real request-capacity or configured deadline boundary to stop a child; free-form replies do not disable active resource controls.
3. Attempt child model switching, tool/trust elevation, sensitive-context routing to a prohibited provider, and silent budget borrowing.
4. Exercise an empty child tool allowlist, a disjoint parent/child allowlist intersection, and a negative delta in every resource-usage dimension.
5. Omit a role, then omit `reasoningLevel` from a configured role. Confirm inherited/default selection for the first and the selected profile's default reasoning for the second. Vary capitalization in the provider ID and a supported reasoning name, such as `high` and `hIgH`; confirm both resolve identically. Edit a valid mapping while running: existing state remains frozen and the new mapping applies to new assignments only after restart. Confirm `/models` and `/reasoning` do not edit it.
6. Restart separately with an unknown or incorrectly capitalized role/field, a non-object entry, missing provider/profile, malformed or empty GUID, missing/disabled profile, provider/profile mismatch, unsupported reasoning, and legacy trusted `agents:roleProfiles`. Include null, empty, numeric, comma-separated, and whitespace-padded reasoning values. Confirm startup fails with a sanitized error before child activity instead of treating the mapping as absent.
7. Add or replace role mappings in repository `.threadsmith/config.json`, then add a repository provider/model entry with the same ID and a different endpoint or credential reference. Confirm trusted roles and their fallbacks still resolve and dispatch through the trusted catalog; repository-only profiles and secret stores cannot supply that route. Inspect captured destinations without writing credential values to logs.
8. In the host harness, combine an application assignment pin, role mapping, inherited preference, and compatible default. Remove each higher-precedence choice in turn and confirm the next source is recorded. Verify only `RoleConfiguration` uses the trusted catalog; pins, inherited preferences, and defaults use ordinary effective-catalog dispatch and its normal repository and eligible secret rules. Switch `toolAccess` between `readOnly` and `inherit` and confirm it cannot change that model authority. Make the preferred profile incompatible with actual context/output, tools, sensitivity, workload, or cost constraints. Confirm a compatible fallback with a reason, or failure before I/O if none exists. No request goes to an incompatible profile; ordinary replies do not require a role-specific structured-output capability.
9. Read saved checkpoints after restarting with different role configuration. Confirm their configured/effective selection, source, fallback, role, schema, and runner version remain inspectable and no interrupted delegated model stream starts automatically.

Expected: trusted role configuration is strict, requires restart, and cannot be redirected by repository content. Assignment pins precede role mappings, inherited preferences, and compatible defaults; every actual request is checked before I/O and fallback stays visible. Persisted inspection preserves selection provenance without resuming child loops. Actual authority never exceeds parent policy, empty tool allowlists deny all, and usage accounting remains correct. Resource-limited exhaustion cannot borrow from siblings. No model output changes routing, tools, trust, sensitivity, context, or budgets.

### MTP-173 — Cancellation, restoration, cleanup, and provenance

1. Interrupt after every delegation checkpoint: accepted, queued/started, child terminal, research join, worktree frozen, review join, integration decision, parent stage/apply, and aggregate validation.
2. Restart and inspect durable delegation records, including role, contract marker, runner version, configured/effective routing, source, fallback, and `Response`. Verify an empty ordinary response remains distinct from a missing/null response in supported legacy structured checkpoints. Confirm inspection does not restart a child model loop; use a new attempt/generation for further delegation. Separately inspect historical execution records without resuming plan steps.
3. Cancel during worker mutation/build/test and simulate Git worktree cleanup failure.

Expected: persisted delegation inspection preserves recorded state and makes no automatic resume claim. A new generation revalidates current repository/worktrees/models/tools/trust/budgets/artifacts/policy and discards late earlier-generation results. Legacy execution records retain side-effect reconciliation safeguards without replaying uncertain writes. Cancellation observes all tasks and tracked processes. Cleanup remains bounded/confined, records blockers, and never deletes user paths directly.


## Host-owned skills and reusable workflows

### MTP-174 — Metadata-only discovery across scopes

1. Install deterministic skill fixtures in organization, machine, user, and repository scopes, with instrumented instruction-body files that record any read.
2. Start Threadsmith and run `/skills`, filtered search, and inspect metadata for compatible and incompatible candidates.
3. Create same-ID candidates across scopes and revoke the organization candidate.

Expected: discovery reads bounded manifests/signature metadata only, never instruction bodies. Results show immutable ID/version/digest, scope, publisher/source, verification, declared requirements, and stable compatibility reasons. Ambiguity requires explicit immutable selection. Lower scopes cannot shadow the organization revocation or silently win by directory order.

### MTP-175 — Package verification and repository-excluding trust

1. Import a correctly signed package and an unsigned package whose exact digest is allowlisted at user scope with `/skills install <archive-path> <source>`.
2. Repeat with tampered content, wrong digest/signature, unknown manifest version, archive expansion/file-count overflow, traversal, link/reparse entry, undeclared file, and a repository file that attempts to add its own signer/allowlist.
3. Revoke a previously valid signer/digest and refresh the catalog.

Expected: only the valid signed and exact-digest-allowlisted packages become invocable. Installation is quarantined, bounded, non-executing, and atomic. Repository-controlled trust changes are ignored/rejected. Revocation prevents new invocation at the next boundary while historical provenance remains inspectable.

### MTP-176 — Compatibility and bounded context loading

1. Inspect and invoke fixtures requiring a missing/disabled tool, insufficient trust, unsupported model capability/workload, prohibited sensitive-data routing, incompatible host/tool version, or excessive required context.
2. Invoke a compatible skill containing required and optional step assets near the context limit.
3. Inspect context provenance and ordering.

Expected: incompatible skills remain metadata-discoverable with stable denial reasons but their bodies do not load. Compatible invocation verifies hashes again, loads only the current step's confined sanitized assets, omits optional material deterministically under pressure, and fails explicitly if required content cannot fit. Skill text is provenance-linked and ordered below host policy, repository rules, trust, tool and host contracts.

### MTP-177 — Typed invocation cannot escalate authority

1. Invoke a fixture with valid typed input and observe schema-validated output/action proposals.
2. Repeat with malformed/excessive/cyclic schemas, invalid input/output, unknown action kinds, an undeclared tool request, and skill text claiming trust, approval, policy change, direct write, validation success, or permission to expose secrets.
3. Attempt `invoke_skill` in an ineligible phase and twice in one turn.
4. Use a verified fixture declaring `read_file` and `search` with `tools:allow = ["invoke_skill", "read_file"]`. Confirm only `read_file` is advertised to the procedure and a requested `search` is denied. Repeat with only `invoke_skill` allowed and confirm no inner tool executes. Add `read_file` to `tools:deny` and confirm deny wins. Restore the original configuration.

Expected: only bounded supported schemas and known host-owned action proposals are accepted. Every actual tool/action is rechecked against current phase, availability, trust, model, policy, and budget. Skill prose cannot grant capabilities, approve itself, mutate directly, bypass exact diff/validation, or override authoritative outcomes. Invalid phase/duplicate calls fail deterministically.

### MTP-178 — Maintained skill procedures

1. Verify/enable maintained analyzer and package-upgrade skills.
2. Confirm their procedures return typed advisory findings rather than executable plans.
3. Apply requested changes through normal direct-edit authorization.
4. Verify removed planning host actions/node kinds are rejected.

### MTP-179 — Workflow cancellation, resumption, version pinning, and revocation

1. Interrupt a maintained workflow after each durable step and explicitly resume it.
2. Install a newer package version while an older invocation is paused; pin the newer version, pin the older version to roll back, and confirm `/skills uninstall` rejects the pinned/active package.
3. Change repository state, disable a required tool, reduce trust, corrupt a referenced asset, and revoke the pinned package between interruption and resume.
4. Attempt a workflow with a cycle, arbitrary expression/code, unbounded loop, nested skill, recursive agent delegation, skill-owned task/concurrency directive, overlapping workers, or a `delegate_agents` call above `maximumAgents`.
5. Pause a verified fixture before an incomplete procedure step, narrow `tools:allow` so one previously permitted declared tool is excluded, and reload configuration before `continue` or `resume`. Confirm the restored procedure neither advertises nor executes that tool despite its presence in the saved plan. Restore the original configuration.

Expected: valid restoration resumes exactly one legal next action without duplicate model calls, children, findings, reviews, worktrees, approvals, mutations, integrations, validation, or terminal events and remains pinned to the original digest. Changed requirements/state/content or revocation fails closed. Invalid workflow graphs never start. Skills can request children only through the ordinary host delegation boundary. Cancellation leaves an inspectable safe host/repository state.

### MTP-180 — Interactive/headless parity, privacy, and diagnostics

1. Run equivalent catalog, inspect, invoke, deny, cancel, resume, and completion cases through TUI and headless surfaces.
2. Export a diagnostic bundle after using a private skill containing canary content and secret-like inputs.
3. Inspect events, telemetry, persisted records, conversation memory, and bundle output.

Expected: both surfaces enforce identical selection, verification, compatibility, action, and workflow rules. Records carry immutable provenance and bounded metrics without hidden reasoning, secrets, raw model payloads, or full private skill bodies. Diagnostic export identifies the skill invocation and verification outcome without copying protected content.

### MTP-181 — Skills, model routing and delegated inspection

1. Run maintained skill examples with configured model/reasoning preferences.
2. Verify ordinary advertised tools and explicit bounded delegation retain policy/trust.
3. Confirm findings grant no write permission and parent edits use the shared transaction/validation path.

## Lifecycle hooks and policy automation

### MTP-182 — Advisory defaults and exact repository approval

1. Add the disabled repository handler from `.threadsmith/config.example`; start Threadsmith and inspect the normalized identity/digest, points, limits, data scope, and secret-reference names.
2. Enable it without approval, then externally approve the exact declaration and enable it again.
3. Return `deny`, change the target/point/limit, and retry.

Expected: repository content cannot self-enable or self-approve. Exact external approval makes the unchanged handler eligible but always advisory/fail-open; denial is recorded as advice. Any authority-relevant configuration change produces a new digest and requires fresh approval.

### MTP-183 — Managed blocking and failure behavior

1. Configure a trusted machine handler and a repository-excluding managed grant for `BeforeToolInvocation`, one denial code, and `FailClosed`.
2. Return the allowlisted denial, a different denial, malformed/oversized output, cooperative timeout, non-cooperative timeout that ignores cancellation, and transient exhaustion.
3. Apply the same grant to `AfterToolInvocation`, `AfterValidation`, and `RunCompleted`.

Expected: only the exact immutable handler/eligible pre-point/allowlisted code blocks. A non-allowlisted denial is advice. Managed fail-closed failures block only at eligible pre-points. The host returns at the configured timeout even when the handler ignores cancellation and discards its late result. After/terminal points always continue and never roll back completed work.

### MTP-184 — Executable and HTTP adapter safety

1. Exercise a JSON-stdio fixture with spaces/metacharacters in data, excessive stdout/stderr, crash, timeout, and child process.
2. Exercise HTTPS and literal-loopback HTTP fixtures with success, redirect, excessive declared/streamed body, 429/5xx retry, cancellation, and a scoped bearer-secret canary.
3. Inspect process arguments/environment, redirected requests, logs, events, persistence, and diagnostics.

Expected: no shell interpolation, command-line secret, ambient environment inheritance, orphan process, automatic redirect, secret forwarding to a changed origin, unbounded body, or leaked canary exists. Retries remain bounded and cancellation kills/stops waiting.

### MTP-EXT-SECRETS — Repository trust and invocation-scoped credentials

Use a disposable repository, a reviewed test package that declares `secret-access`, and a synthetic user-owned credential.
Open the extension manager at read trust. Verify the displayed trust requirement and the rejected load.
Grant the required repository trust through the normal repository workflow. Explicitly load the same package.
Invoke a tool with its declared reference. Check its safe response and the host completion event.
Attempt an undeclared reference. Confirm failure without disclosure. Unload the package and verify its tool leaves the catalog.

### MTP-EXT-SETTINGS — Repository extension settings snapshots

Prerequisites: use a disposable repository and a reviewed extension that exposes non-secret configuration in an observable test operation. Use its stable descriptor ID. Never put a real password in settings.

1. Add its `settings` section to `.threadsmith/extensions.json`, with a string, a null value, and a logical secret reference. Add a second extension's section with a distinct non-secret marker.
2. Load it explicitly through `/extensions`. Confirm it receives only its own values and the active repository identity. Confirm the logical reference stays a reference.
3. Edit the values. Confirm the active generation is unchanged. Explicitly unload/load it and confirm the new values appear. Exercise hot replacement through the host API if available; old in-flight calls must retain their original view.
4. Make a value a JSON number or exceed a documented bound, then explicitly reload or replace. Confirm `ExtensionSettingsInvalid` without configuration contents; a failed replacement leaves the predecessor active.
5. Start in repository A, then `/open` repository B. Confirm discovery/manual loading fails with `ExtensionRepositoryStale`, and an A-generation tool cannot execute in B. Restart in B before loading extensions there.
6. Add an `autoLoad` request and restart. Confirm no extension is constructed automatically.

Expected: settings are bounded data and immutable per generation, not secret or code-execution authority. Repository switching does not reuse A's settings for a new load in B. See the [extension authoring guide](../extension-authoring/authoring-guide.md#repository-settings) for limits and the trusted in-process-code limitation.

### MTP-185 — MCP/extension adapters, recursion, and lifecycle correlation

1. Register an already-connected MCP capability and active extension hook capability; invoke each through its existing policy/lease/budget identity.
2. Have the MCP handler invoke an internal tool and have each handler attempt the same hook recursively.
3. Open a repository, invoke a tool, submit an ordinary `edit_source` call, stage a multi-file mutation and toggle an individual preview, apply it, validate/correct, complete/fail a run, activate an extension, and auto-connect MCP.

Expected: internal MCP execution suppresses ordinary tool hooks while retaining nested hook audit. Same operation/handler/point recursion and depth overflow are suppressed deterministically. Retired plan hook points have no live producer. Initial staging emits one `MutationStaged`; preview toggles emit none. The multi-file transaction emits one `MutationApplied` after completion. Successful MCP auto-connect emits one `McpConnected` after imported tools are published. Completed boundaries cannot be rewritten.

### MTP-186 — Persistence, restoration, management parity, and redaction

1. List, inspect, approve/revoke, enable/disable, test, and query audit through `/hooks` and the equivalent `HeadlessShell` methods; configure two handlers at the tested point and select only one for `test`.
2. Interrupt before/after handler I/O and before/after owning durable outcomes; restart and inspect reconciliation.
3. Run retention and diagnostic export after envelopes/advice contain secret-like canaries and private metadata.

Expected: both surfaces return equivalent normalized state, and the test command invokes only the selected handler. Migration 6 preserves exact approvals and bounded audit outside repository control. No handler is blindly replayed; only explicitly idempotent unresolved pre-actions can be freshly invoked. Secret values and raw prompts/arguments/diffs/files/results/logs remain absent from audit, events, telemetry, UI, CLI, and diagnostics.


### MTP-187 — Typed local Git investigation

1. In a disposable Git repository, create staged and unstaged changes, two branches with a common merge base, a root commit, a non-ASCII rename, a literal pathspec-metacharacter filename, and binary files with NUL-free invalid UTF-8.
2. Invoke `git_diff` in every mode, then `git_log`, `git_show`, `git_blame`, and `git_compare_branches` through equivalent interactive and headless model turns.
3. Confirm bounded normalized results, merge base, ahead/behind counts, exact rename/path-filter values, binary classification without decoded replacement text, process-bound truncation, root-commit changes, and provenance are equivalent.

Expected: no pager/editor opens, no remote is contacted, and no working-tree or Git metadata changes are introduced. A literal filter selects only the exact filename, and output beyond the process bound reports truncation.

### MTP-188 — Git input and helper denial

1. Submit revisions beginning with `-`, revisions containing whitespace, rooted/escaping path filters, and excessive limits.
2. Configure pager, external diff, and text-conversion helpers that would create a marker file if invoked.
3. Cancel a long-running query.
4. Remove `git` from `tools:allowedExecutables`, then invoke each Git-backed tool.
5. Configure prohibited descendants and a narrowed approved root, then request an unfiltered diff, commit show, and branch comparison.

Expected: malformed inputs and non-allowlisted Git fail before process launch, helper marker files are absent, and cancellation terminates the tracked query without mutation. Recursive entries and patch content never expose prohibited or out-of-scope descendants; disclosed omissions set truncation.

### MTP-189 — .NET repository inventory

1. Open a multi-targeted solution containing project references, central and project-local package versions, and test/non-test projects.
2. Invoke `dotnet_inventory` after semantic loading with a different caller-supplied selected-solution path and repeat under degraded semantic confidence.
3. Repeat with one loaded project or `Directory.Packages.props` prohibited, outside the approved root, and behind a reparse component.

Expected: deterministic solution/project/TFM/reference/package/test results derive selected-solution provenance from the loaded workspace and identify version source, confidence, and omissions. Every metadata path is policy-checked before reading; confined requests fail without inspecting excluded metadata. No restore, build, or assets mutation occurs.


### MTP-190 — NuGet health offline and trusted-source modes

1. Open a centrally managed multi-targeted project with current `project.assets.json` containing direct and transitive packages.
2. Invoke `nuget_health` offline, then remove/stale the assets and repeat.
3. From trusted machine/user configuration, configure a named HTTPS advisory source; allow its host and invoke configured-source mode against packages with vulnerable, deprecated, and outdated records.
4. Repeat with a private source using `username` plus a logical `secrets:` reference; inspect effective process arguments, normalized evidence, and the temporary NuGet configuration while the child is active.
5. Deny the source host, deny the secret reference, remove `dotnet` from executable policy, disconnect the network, and repeat separately.

Expected: offline inventory never starts `dotnet` or restores and reports asset time/staleness/completeness. Network mode runs separate bounded advisory categories, discloses source authority/omissions, and fails or returns explicitly incomplete evidence when policy, executable, or source access is unavailable. Credentials and raw feeds never appear in arguments, results, events, or logs; no package or lock state changes.

### MTP-191 — Typed exploratory build, analyzer, and formatter check

1. Invoke `dotnet_build` and `dotnet_analyzers` for host-enumerated Debug/Release project/solution and TFM scopes.
2. Invoke `dotnet_format_check` on known clean and drifting sources, hashing tracked source files before and after.
3. Attempt arbitrary properties, loggers, response files, runsettings, adapters, environment variables, paths outside approved roots, and command fragments.

Expected: effective arguments are closed, tokenized, confined, and always include `--no-restore`; diagnostics are normalized and bounded. Formatter drift returns non-success without changing source hashes. Unsupported fields are absent from schemas or rejected before launch. All evidence is `Exploratory` and does not alter authoritative acceptance state.

### MTP-192 — Diagnostic query dimensions and pagination

1. Produce compiler and analyzer diagnostics across multiple projects, TFMs, files, severities, and runs.
2. Query individually and jointly by invocation/run, project, file, code, severity, origin, and baseline class; page at boundaries and beyond the final page.

Expected: stable deterministic pages return exact totals and `hasMore`, retain exploratory authority/provenance, reveal no raw full logs, and cannot overwrite or satisfy authoritative diagnostics.

### MTP-193 — Stable test discovery and targeted execution

1. Discover tests in xUnit and Microsoft.Testing.Platform projects containing duplicate short names, parameterized cases, namespaces/classes/methods, and traits.
2. Narrow discovery by exact namespace, class, method, and available trait metadata; run one issued identity.
3. Attempt a fabricated identity, an identity from another repository, an expired identity, and a previously issued identity after approved-root/prohibited-path policy narrows.

Expected: discovery does not restore or build, returns bounded stable repository-bound identities and an exact filter explanation, and targeted execution generates the filter rather than accepting model filter text. Invalid, cross-repository, expired, ambiguous, or newly prohibited identities fail before process launch.

### MTP-194 — Native validation cancellation, bounds, and parity

1. Cancel long build, analyzer, format, advisory, discovery, and targeted-test invocations; separately force timeout and oversized process/package/diagnostic/test output.
2. Repeat equivalent successful and rejected invocations through interactive and headless turns.

Expected: cancellation/timeout terminates tracked process trees, bounded results disclose truncation/omissions, started activities complete with normalized status, and both surfaces return equivalent normalized JSON and `Exploratory` authority.


### MTP-195 — Call hierarchy dispatch, cycles, and traversal limits

1. Open a trusted multi-project C# solution containing direct/static/constructor, interface, virtual/override, extension, local-function, delegate, recursive, generic, and mutually recursive calls.
2. Resolve stable root IDs with `find_symbol`, then invoke `call_hierarchy` with the simplified model schema for incoming, outgoing, and both directions at depths 0, 1, and 3.
3. Confirm the model-facing schema rejects nested `limits` while the host still discloses node/edge/time omissions when internal bounds are reached, then cancel a large traversal.
4. Change a source file and cross the semantic invalidation boundary while a long query is active.

Expected: the model-visible result is a compact call list or symbol fallback with source path/range, compiler-known dispatch, ambiguity, cycle closure, and bounded omissions. The host-owned structured result retains source provenance, confidence, one workspace generation, and internal traversal metadata. Depth is the only model-visible traversal hint; node/edge/time bounds are host-owned and report precise omissions. Reflection/dynamic/runtime-only targets are never claimed complete. Cancellation returns no partial success, and a result from a no-longer-current generation is discarded.

### MTP-196 — Explainable symbol impact and degraded confidence

1. Query `symbol_impact` with only a stable symbol ID for an interface member referenced by production code, implemented/overridden in multiple projects, consumed by dependent test projects, and declared or referenced in generated and linked files.
2. Inspect the ranked model-visible impact list and compact relationship reasons; confirm nested traversal limits are rejected and host-owned bounds still disclose omissions when reached.
3. Break one project or remove build trust, reload semantic state, and repeat.

Expected: the model-visible result contains ranked loaded reference, caller, implementation/override, dependent project/test, and generated/linked evidence with compact reasons and bounded omissions. The host-owned structured graph retains confidence, generation, and internal traversal metadata. Impact never presents itself as whole-program proof or mutation approval. Below `PartialCompilation`, the tool is unavailable/fails with the current confidence rather than silently using text heuristics.

### MTP-197 — Closed C# pattern schema and malicious-input denial

1. Invoke `csharp_pattern_search` with the flat model schema for declaration, type, method, property, field, attribute, invocation, object-creation, and member-access shapes.
2. Exercise exact name, containing type, file/directory scope, each documented closed modifier, and attribute matching with and without the `Attribute` suffix.
3. Confirm nested `pattern`, schema version, capture, result-limit, and timeout fields are rejected; submit unsupported modifier, malformed/oversized identifier, rooted/escaping scope, source/regex/script fragments, and unexpected executable fields.
4. Hash the repository before and after and monitor child process/network activity.

Expected: the model-visible result contains bounded file/range matches and omissions, while the host-owned structured result retains confidence, generation, and completeness metadata. Unsupported or escaping input fails before query execution. No assembly/analyzer/plugin is loaded, no process/network starts, and repository hashes remain unchanged.

### MTP-198 — Generated-code inventory, provenance, bounds, and parity

1. Open a trusted multi-TFM solution containing checked-in `.g.cs`/`.generated.cs`, SDK `obj` output, linked generated source, and a real incremental source generator whose output is already loaded.
2. Invoke `generated_code_query` as inventory-only and with content enabled at small/large document and character bounds; narrow by project/document path.
3. Remove available generator-origin metadata, repeat after invalidation/reload, and compare equivalent interactive/headless turns.
4. Confirm no generator/build/restore/process starts during the query and no source file changes.

Expected: only already-loaded classified documents appear. Origin is `FileConvention`, `SourceGenerator`, `CompilerOrSdk`, or explicitly `Unknown`; missing provenance is never inferred from content. Content/document truncation and omissions are explicit, linked classification is retained, stale generations are rejected, and interactive/headless normalized JSON is equivalent.


### MTP-199 — Lifecycle preview and rollback

1. Create, move, delete and replace source through ordered `edit_source` operations.
2. Review exact lifecycle diff/risk and authorize a valid subset.
3. Verify final bytes, encoding/BOM and applied paths.
4. Roll back the latest retained edit; confirm original bytes and truthful outcome.

### MTP-200 — Lifecycle conflict and hard-path denial

1. Exercise existing create/move destinations, missing sources, path escapes and protected roots.
2. Introduce external changes during exact review.
3. Verify no unauthorized write; rollback/compensation must preserve unexpected bytes and report recovery when needed.

### MTP-201 — Case-only moves and filesystem semantics

1. On each supported filesystem, move a source through an intermediate path to a differently cased original name.
2. Follow the move with replacement and verify spelling, encoding and final bytes.
3. Exercise compensation and rollback with external changes; one physical baseline identity must have one owner.

### MTP-202 — Lifecycle interruption and frontend parity

1. Interrupt multi-file lifecycle edits at temporary write, removal, publication and verification boundaries.
2. Verify compensation touches only owned effects, preserving unexpected external changes.
3. Reopen unresolved effects and verify recovery fencing and retention of required evidence.
4. Compare interactive/headless receipts and final validation.

### MTP-203 — Release output, cross-publish, and Linux ownership safety

1. Run each platform builder on its matching OS with an absolute output root containing spaces and confirm the artifact is created under that exact root.
2. On x64 Windows and Linux runners, cross-publish the platform's ARM64 target and confirm required apphosts/content and the staged manifest are validated without attempting to execute ARM64 binaries.
3. On matching native architectures, confirm application version, scripting-worker smoke execution, and the staged `tools/rg(.exe) --version` check run and pass; launch installed Threadsmith from a clean environment without `rg` on `PATH`, perform a literal repository search, and confirm the app-local binary is used.
4. On Linux, install into an absent prefix, upgrade the marked installation, and install into an empty unowned prefix.
5. Repeat with a non-empty unowned prefix containing a sentinel, a mismatched marker, a symbolic-link prefix, an unrelated existing launcher, `/`, a relative prefix, and a prefix containing `.` or `..` path segments.

Expected: absolute roots are preserved; cross-published payloads package successfully without executable-format failures; the pinned official RID-matched ripgrep binary and MIT/Unlicense provenance notices are present; matching native payloads execute both product and ripgrep smoke checks; installed literal search does not depend on `PATH`; recognized Linux upgrades replace only the marked product tree; every unsafe/unowned collision is refused before deletion and its sentinel remains unchanged.


### MTP-204 — OpenAI-compatible reasoning modes and honest control

1. Configure one selectable `standardEffort`, `mappedEffort`, and `chatTemplate` profile, plus one `fixed`, `alwaysOn`, and `unsupported` profile, using only sanitized local endpoints.
2. Run `/reasoning` on each profile and try every advertised and one unadvertised level.
3. Inspect captured request JSON from a deterministic server while tools, structured output, temperature, streaming, and maximum-output tokens are enabled.

Expected: selectable profiles emit only their exact compiled reasoning fragment; unadvertised levels fail before network I/O. Fixed/always-on profiles report non-controllable reasoning, unsupported profiles reject level changes, and host-owned request fields remain unchanged.

### MTP-205 — Reasoning response isolation and privacy migration

1. Stream fragmented `reasoning_content`, legacy `reasoning`, `reasoning_text`, visible content, tool calls, usage, and `[DONE]` from a deterministic server under their matching response modes.
2. Enable `/thinking on`, complete the turn, disable `/thinking off`, restart Threadsmith, and inspect SQLite `domain_events`, diagnostics, telemetry, hook audit, conversation archive, memory, and context inspection.
3. Seed a legacy `modelReasoningObserved` row containing a unique canary, run startup migration 7, and inspect the database directly.

Expected: accepted reasoning appears only in live transient streaming when enabled and is never archived as visible assistant content. The canary appears in no new durable or general observer output; migration 7 removes the historical row transactionally while preserving ordinary events.


## MTP-243 — Claude-style metadata discovery and inspection

1. Create `.claude/skills/review-local/SKILL.md` with portable `name`, `description`, and instruction body.
2. Start Threadsmith and run `/skills list`, then `/skills inspect claude:Repository:review-local`.
3. Confirm the entry is labeled Claude-style/unsigned, reports the pinned contract and compatibility, and does not display the instruction body.
4. Add an alias, anchor, linked resource, or oversized frontmatter and refresh.
5. Confirm the candidate fails closed with a bounded diagnostic and no script/resource executes.

## MTP-244 — Claude-style immutable activation boundaries

1. Use a compatible skill with one strict-UTF-8 reference and one executable resource.
2. Activate it through the governed compatibility boundary.
3. Confirm the text is provenance-labeled, the executable remains inert, and the exact source digest is recorded.
4. Change any eligible resource byte before a subsequent activation.
5. Confirm the digest changes and stale identity cannot continue under the prior selection.

## MTP-245 — Repository model selector and restart

1. Configure at least two enabled models under distinct providers, then start Threadsmith.
2. Run `/models`; confirm models appear indented beneath provider-name headings, with providers and models alphabetically ordered and the current marker preserved. Headings must not be selectable. Filter by a provider name and then a model name; confirm only matching groups remain and selecting a model uses its correct provider/profile, including when two providers have identically named models. Clear the filter, navigate across headings and through a long list with arrows/Home/End/PgUp/PgDn, and verify cancellation, resize, native selection, and `Ctrl+C` behavior. Confirm context/output limits and reasoning capability still reflect the selected model.
3. Select the second model and inspect `.threadsmith/config.json`.
4. Confirm provider id, stable profile GUID, and reasoning are updated together while unrelated properties remain.
5. Restart and confirm the repository model is restored and handles the next request.

## MTP-246 — Reasoning reset and context transition

Before switching models, complete a request and run `/reasoning` with a different supported level. Confirm MAIN's header and F2 details show the new setting before another request, while the existing context estimate and usage counters remain unchanged. Try an unsupported level and confirm the header retains the accepted setting. Child headers retain their own request settings.

1. Select reasoning `high` on a model that supports it, then switch to a model that does not.
2. Confirm reasoning becomes `none`, the terminal lists only valid choices, and the setting persists.
3. Confirm the status immediately shows the new model/context limit but no stale old-request percentage.
4. Submit the next request and confirm context occupancy reappears under the new limit while cumulative token usage is unchanged.
5. Corrupt either repository provider/profile id and restart; confirm startup reports repair guidance instead of falling back to the user default.

## Operation-duration and transient-activity checks

### MTP-207 — Default-on request/tool duration and activity lifecycle

1. Remove `tui:showOperationDurations` from user and repository configuration and start an interactive session with a deterministic slow model plus a deterministic built-in tool.
2. Submit a request that reasons, invokes the tool, reasons again over the result, and streams a final answer.
3. Observe the active status and transcript through every transition; record the displayed total-turn and tool durations alongside deterministic telemetry/event evidence.
4. Repeat with whitespace-only leading chunks, model failure, malformed output, tool failure, timeout, cancellation, and immediate/slow status-surface completion.
5. With reasoning display off, have the model emit ordinary commentary before invoking a tool. Repeat with commentary ending in no newline, one newline, and two newlines (LF and CRLF), with Markdown rendering on and off. Confirm exactly one blank line separates the commentary from the completed tool block, including after resizing; hidden reasoning must remain hidden.

6. Apply an edit that waits for compiler/analyzer feedback with reasoning display off. After consolidated feedback arrives, delay the model's next output. Repeat with the host wait deadline reached while checks remain pending; allow those checks to finish during model processing. Also delay graph refresh so replacement checks for the same edit start and finish after feedback handoff. Confirm `THINKING` resumes with total-turn elapsed at the feedback handoff, remains visible through late check starts and completions, and clears on model output or run completion. While the host is still waiting, the activity must describe the checks rather than model thinking.

Expected: duration display defaults on. `THINKING` shows increasing total-turn elapsed, yields to live tool elapsed, resumes without resetting after tool completion or consolidated edit-feedback delivery, and disappears before final visible output or terminal host outcome. One tool marker reports the authoritative execution duration. No completed host-generated `THINKING`, duplicate status row, timer transcript flood, deadlock, cursor artifact, or fabricated duration remains. Displayed final duration aligns with the tool span/event boundary.

### MTP-208 — MCP duration, source identity, and failure boundaries

1. Configure sanitized stdio, SSE, and streamable-HTTP MCP fixtures with controlled response delay, one retry case, failure, timeout, and cancellation.
2. Invoke one imported tool from each transport and observe active/completed activity plus telemetry.
3. Inspect plain-text output, durable events/projections, logs, diagnostic bundle, and configuration after each outcome.
4. Restore one legacy event without source/duration and inject invalid negative/overflow duration metadata.

Expected: each admitted remote call appears in TUIKit as a live `MCP: <profile/tool> - running` block before completion, with an independent timer. One retained `MCP: <profile/tool> - <outcome>` block follows with remote invocation duration; no duplicate `TOOLS:` result is emitted. Policy/approval waiting is not mislabeled as remote duration. Retry semantics are included consistently in the logical remote boundary. Legacy data omits duration; invalid data degrades safely. No endpoint, header, token, arguments, result body, SDK type, or timer tick leaks.

### MTP-209 — Duration setting precedence and real-terminal responsiveness

1. Verify missing setting, user `true`/repository `false`, user `false`/repository `true`, both `false`, malformed scalar, and restart behavior using `tui:showOperationDurations`.
2. For each effective state, run an ordinary response, a built-in/extension tool, and an MCP invocation.
3. Repeat on Windows Terminal, a common Linux terminal, macOS Terminal/iTerm, SSH, and one multiplexer with `NO_COLOR` and plain-text/redirected test surfaces where applicable.
4. During active timers, select/copy transcript text, use `Ctrl+C`, paste exact 10 KB and 100 KB payloads, resize, open/cancel selectors, scroll native history, cancel the run, and exit the shell.

Expected: one setting controls all request/tool/MCP duration text and defaults on; repository precedence follows the standard configuration chain. Disabled mode retains `THINKING`/`TOOLS`/`MCP` words and outcomes but performs no periodic duration redraw. Refresh never exceeds four visual updates per second and does not degrade paste, selection, input, streaming, resize, scrollback, cancellation, or shutdown. Headless structured output and execution/telemetry behavior remain unchanged.

### MTP-210 — Codex catalog parity and unauthenticated availability

1. Capture the reviewed sanitized Pi model-list snapshot and compare it with the Threadsmith user provider catalog by provider/model identity only.
2. Apply the atomic user-catalog update and restart Threadsmith without a Codex OAuth session.
3. Run interactive and headless model listings and inspect defaults plus unrelated provider/model entries.
4. Attempt to select and invoke one unauthenticated Codex model.

Expected: the original 14 mapped profiles remain unchanged and all seven reviewed Codex profiles appear exactly once with stable IDs. Unrelated providers/defaults are preserved. Codex profiles remain visible but honestly unavailable with login guidance; no silent provider/model fallback, network request, credential lookup from Pi, or catalog corruption occurs.

### MTP-211 — Independent Codex OAuth lifecycle and privacy

1. Complete interactive browser login, restart, force expiry/refresh, logout, and re-login; repeat with the headless pasted-callback path. After an account's priority eligibility changes, run `threadsmith --codex-login` without logging out, wait for model discovery, and restart. Verify that priority activation uses the newly advertised capability and never falls back to normal.
2. Exercise denied consent, wrong state/issuer/redirect, callback-port collision, malformed token response, concurrent refresh, network failure, timeout, and cancellation.
3. Inspect owner permissions and recovery behavior for the user token cache on Windows, Linux, and macOS.
4. Search repository files, catalogs, SQLite, archive/memory, prompts, hooks, logs, telemetry, diagnostics, errors, and Pi configuration for side effects or credential material.

Expected: Threadsmith owns an independent PKCE grant, validates trusted authority/resource boundaries, coalesces refresh, and clears local credentials on logout. No token/code/state/challenge URL/account identity is exposed or stored outside the owner-protected cache. Pi credentials/configuration are never read, copied, or mutated.

### MTP-212 — Native Responses streaming, reasoning, and tools

1. For each Codex capability class, run a basic streamed response, a reasoning response, and a tool call/result continuation using exact sanitized fixtures and then a maintained live account.
2. Fragment content, reasoning, tool-call IDs/names/arguments, usage, and completion events across arbitrary stream boundaries.
3. Exercise retryable/non-retryable HTTP failures, malformed required events, unknown optional events, unsafe replay, cancellation, and logout during an in-flight request.
4. Inspect public/durable projections and compare the request endpoint/body with the pinned Codex Responses fixture.

Expected: the dedicated Codex adapter uses native Responses, normalizes host-owned chunks and correlated tool continuation exactly once, keeps reasoning transient, and honors cancellation/replay safety. Unknown required shapes fail closed; optional shapes remain bounded. No Chat Completions request, hosted-tool bypass, raw body, token, response ID, or provider wire type leaks.

### MTP-213 — Codex output reserve, switching, and live parity

1. Select `gpt-5.3-codex-spark` with its reviewed context/provider-output maxima and a smaller request-default output reserve; inspect status and context before and after a request.
2. Switch large↔small and Codex↔OpenAI-compatible profiles while idle and during an in-flight generation; repeat reasoning-compatible and incompatible switches.
3. Run near-budget requests and verify provider maximum, requested output cap, governed input capacity, actual usage, and cumulative session usage independently.
4. Exercise each of the seven reviewed Codex model IDs against maintained live availability, recording account-specific unavailable outcomes without changing catalog truth.

Expected: provider maximum output may equal the context window while the smaller request reserve preserves positive input capacity and total context bounds. Switching is generation-fenced, next-request dispatch and status/context refresh are truthful, stale percentages are cleared, and cumulative usage is unchanged. Account/subscription unavailability is reported honestly without fallback or metadata fabrication.

### MTP-214 — Canonical tools, native transport, and wire capacity

1. Configure built-in, extension, MCP, and unavailable/disabled tool candidates with schemas containing reordered object members, reordered `required` values, absent defaults, explicit `null` defaults, and one invalid duplicate property.
2. Inspect two equivalent requests, then enable one optional MCP tool and inspect again.
3. Run one native OpenAI-compatible and one Codex request near the selected model input limit; repeat with a deterministic legacy adapter.

Expected: equivalent eligible inventories have the same digest and byte order, unrelated core tools retain order, explicit `null` remains distinct from absence, and invalid schemas fail before network dispatch. Native requests contain one schema inventory only; legacy requests contain one textual inventory. `/context inspect` reports logical, wire, stable-prefix, native/text, framing, and reserve costs, and an oversized exact estimate is denied.

### MTP-215 — Structured chronology and append-only tool continuation

1. Run a conversation containing alternating complete user/assistant turns and a tool call/result.
2. Capture sanitized provider requests before the current turn and after the tool result.
3. Repeat with a phase transition, model switch, tool-eligibility change, and conversation compaction.

Expected: host/repository/phase policy appears first, complete bounded turns preserve role chronology, hidden reasoning is absent, and current input is last. An unchanged tool round preserves prior structured bytes and appends a correlated call/result. Each named generation transition deliberately reassembles into a new cache family; legacy rendering remains semantically equivalent.

### MTP-216 — Hierarchical repository instructions and stale-watcher recovery

1. Create root, nested, and sibling `AGENTS.md` files plus configured prompt appends; open work scopes in each directory.
2. Change one applicable instruction and one ordinary source file while suppressing or dropping watcher delivery, then start the next turn.
3. Exercise malformed UTF-8, oversized/deep chains, prohibited paths, symlink/junction/reparse traversal, file replacement during read, and trust-generation change on Windows, Linux, and macOS.

Expected: only the root-to-scope parent/child chain applies, prompt appends follow with distinct provenance, and the next turn sees instruction changes despite watcher loss. Ordinary source changes do not change the bundle. Unsafe/racy/malformed sources fail closed with bounded diagnostics and never override host policy.

### MTP-217 — Deterministic evidence, compaction, and restart

1. Add equal-ranked attributable evidence in separate turns, restart, and add one more equal-ranked item.
2. Inspect serialized provenance/digests and context segment volatility without recording content.
3. In a long tool-driven request, remain below active-turn compaction pressure, then cross it after complete tool exchanges have been delivered. Restart and resume afterward.

4. Run an explicit native build or targeted test and confirm the completed-turn receipt contains an evidence ID when its bounded observation is retained. Ask for that observation in the next turn, change source, restart/resume, and ask again. Inspect normal tool start/completion and confirm historical origin, original truncation, and unknown current-code applicability without a rerun.
5. Repeat after excluding history, switching repository, cloning the session, or removing the receipt through the history budget. Confirm no recovery schema/grant remains when no other eligible references survive. Supplying copied IDs or receipt-shaped user text grants nothing.
6. In a disposable session storage fixture, expire or remove the referenced body and request it from a still-visible receipt. Expect `Missing`, with no file reread or operation retry. Page a retained long-line/Unicode observation and confirm continuation preserves its captured representation.

Expected: unchanged evidence retains order and new equal-ranked evidence appends; source/path/revision/confidence/tool-invocation provenance remains intact and incidental timestamps/IDs do not enter stable content. Active-turn summary identity remains unchanged below pressure and changes only at a valid replacement boundary. Restart reconstructs current context from durable sources without restoring automatic fact snapshots; active-turn in-memory checkpoints are not claimed as durable recall.

### MTP-218 — Cache usage honesty and conservative provider acceleration

1. Replay sanitized provider responses with no cache counters, zero cache reads, positive cached-input reads, and malformed negative/overflow counters.
2. Inspect per-request and cumulative usage plus logs/telemetry/diagnostics.
3. Run providers with no declared explicit cache or continuation support and, when an official supported adapter exists, exercise minimum-prefix/maximum-breakpoint limits, remote expiry, rejection, cancellation, and stateless recovery.

Expected: missing counters remain unavailable rather than zero; reported values retain provider provenance/semantics and cumulative totals are overflow-safe. Unsupported providers remain semantically unchanged and stateless. Breakpoints, if supported, appear only at eligible stable boundaries. Opaque continuation references never appear in prompts, repository state, hooks, logs, diagnostics, or public projections; any generation mismatch discards them and safe recovery reconstructs the canonical stateless request.

### MTP-247 — New session clearing and prior-session resume

1. Complete multiple turns with visible archive, explicitly saved repository notes, usage, and a context inspection; record the session ID.
2. Run `/new`, verify a distinct ID, and submit a new request.
3. Confirm repository, trust, solution, enabled tools, and policy remain while the new request contains no prior-session conversation, usage, run, inspection, or provider continuation; explicit repository notes remain eligible by relevance/mode and retired automatic snapshots stay absent.
4. Detach output scrolling and select some existing output. Run `/resume <recorded-id>` and confirm restored conversation mode, usage, model/reasoning, and status. Verify the output is replaced with chronological saved user messages and assistant replies, positioned at the latest exchange with selection cleared. Press Home and resize; previous-session output must remain absent and restored messages must remain correctly styled.
5. Repeat through `/resume` selection, including the current session, and with an empty archive, expired message bodies, and history beyond the output retention limits. Verify empty history clears output, missing bodies receive placeholders, omissions are reported, and historical tools/reasoning/progress are not replayed. Attempt a missing or other-repository ID and confirm existing output remains intact.
6. Using disposable history fixtures, resume supported schema-2 repository/approval/mutation events, including a previously read-only catalog entry, then submit a fresh request. Confirm normal continuation, the currently opened workspace/trust/solution binding, and no historical tool, approval or write replay. With no current binding, historical runtime identities and compiler readiness must be cleared until an explicit repository open. With a genuinely unsupported future event, confirm an explicit read-only banner and actionable new-request rejection rather than a missing-session error. Repeating resume must re-evaluate the history while retaining that restriction if it remains unsupported.
7. With a scripted response, emit visible commentary and a tool call, accept steering, then emit partial assistant text before cancellation or a provider failure. Restart and resume the session. Confirm saved replies appear once alongside the original request and steering. Submit a continuation and inspect its raw model request for the same bounded prior exchange. Partial text must not create a successful run outcome; the current run's archived responses must not be duplicated as recent history during later tool rounds. Repeat with a normally completed response to check that final replies are not archived twice.

Expected: transitions complete only at a safe boundary and status contains no values retained from the session being left.

### MTP-220 — Repository selector, mismatch, and failure atomicity

1. Create several sessions and run `/resume`; verify newest-first bounded labels, current marker, state, time, preview, clone marker, and model/reasoning.
2. Cancel the selector, select the current session, then select another session.
3. Try malformed, missing, and another-repository exact IDs.

Expected: cancellation/current selection is idempotent; failures are actionable and leave the original session usable without repository/trust/solution changes.

### MTP-221 — Clone return, divergence, and privacy

1. Build a source session with multiple turns, explicitly saved repository notes, usage, and non-default reasoning; run `/clone`.
2. Copy the printed `/resume <source-id>` line. Add a clone-only turn, resume the source, add a source-only turn, and alternate twice.
3. Inspect persisted clone state.

Expected: source and clone diverge independently with new identities and inherited-versus-new usage; no active run, approval, transaction, worker/hook lease, hidden reasoning, raw provider transcript, credential, or opaque continuation is copied.

### MTP-222 — Transition safe-boundary rejection

Attempt `/new`, `/resume`, and `/clone` during model streaming, ordinary tool, MCP, mutation, validation, hook, skill workflow, selector, and delegated work.

Expected: each waits through an existing cancellation boundary or rejects with safe-boundary guidance; no mixed session/model/context/status state becomes visible.

### MTP-223 — Restart, catalog load, and real-terminal compatibility

1. Restart and resume exact and selector-selected sessions from the SQLite catalog.
2. Repeat new/resume/clone with a large bounded catalog.
3. Exercise narrow/wide resize, 100,000-character bulk paste, native transcript selection, `Ctrl+C` copy, selector cancellation, and the clone return command.

Expected: interaction stays responsive and selectable, labels remain bounded, `THINKING` stays transient, and no secrets or raw bodies appear in diagnostics.

## Public release legal closure

1. Run `pwsh -File eng/release/Test-ReleaseContracts.ps1`; confirm closed/current evidence, deterministic notice/SPDX output, expired-decision rejection, exact RID runtime staging, and aggregate compliance binding pass.
2. On each maintained runner, build its two exact RIDs from an empty output root. Inspect the staged payload and resulting archive/installer for `LICENSE`, ripgrep provenance, `third-party/THIRD-PARTY-NOTICES.txt`, `third-party/sbom.spdx.json`, all three `third-party/dotnet-runtime/` files, and `release-compliance.json`.
3. Confirm SQLitePCLRaw's Apache/SQLite notice, TUIKit's MIT package license, and the supplemental embedded-font attribution/WTFPL notices appear. Confirm SBOM package identities and TUIKit's aggregate embedded-resource entry equal the exact reviewed restore closure; retired frontend packages are absent.
4. Remove or modify one runtime notice, SBOM, compliance sidecar, artifact, RID, or digest and confirm packaging/aggregate publication fails before attachment. Expire the Windows decision in a temporary evidence copy and confirm validation rejects it without changing repository authority.
5. Rehearse Windows x64/arm64 install, upgrade, uninstall and legal-file accessibility; Linux x64/arm64 archive/install/uninstall; macOS x64/arm64 package/sign/notarize/install/uninstall. Confirm clean reruns, user-state preservation, immutable tag/head fencing, and no signing/OAuth canary leakage.

### MTP-258 - Subagent working notes and exact evidence retrieval

1. Open a trusted repository with raw model logging enabled. Use the default child compaction settings from the user guide. Ask an Explorer, SecurityReviewer, and ArchitectureReviewer to independently inspect how `delegate_agents` handles `readOnly` versus `inherit`, then compare conclusions without editing files.
2. Inspect requests by child run ID. Confirm older completed tool exchanges can become working notes, initial role/task/instructions/evidence stay exact, recent call/result pairs remain together, and a replacement advances `HistoryRewriteGeneration`. Confirm summary requests are separated from ordinary role requests in the analysis and included in total usage.
3. Ask a child to retrieve an earlier inspected result by evidence ID when exact detail is needed. Confirm `read_agent_evidence` returns stored content, does not repeat filesystem searches, and cannot read unknown, stale, cross-session, or another child's undisclosed IDs.
4. Repeat with `agents:delegation:compaction:enabled=false` in trusted configuration. Confirm there are no child summary requests. Compare aggregate input, cache reads, output, requests, wall time, inspected sources, and usefulness. Do not count cache reads twice or treat a cheaper incomplete answer as a win.
5. Vary scope with a cancellation review by Implementer/TestReviewer/PerformanceReviewer, a narrow configuration question, and an unrelated multi-file investigation. Test token-only and percentage-only triggers, cancellation during a summary, and a provider failure. Confirm failure preserves the old history and cancellation still stops the child.
6. Set the child wall-time limit to zero, then separately disable operational limits. Confirm a long-running child is not stopped by an additional delegation-tool timer. Cancel one child while siblings are running; confirm usable sibling results survive the partial join, including when the cancelled child has no response and fallback-summary length is unlimited. Restore a positive child deadline and confirm it still applies.
7. Include a completed tool exchange exceeding 65,536 tokens but fitting the selected model's input capacity. With child `compaction:summary:maximumInputTokens=0`, confirm that exchange can later enter a summary and does not permanently prevent further replacements. A configured smaller positive cap may reject the candidate without losing history. Restore temporary configuration after testing.

Expected: Useful unconstrained role responses with periodic, optional history reduction and retrievable original evidence. Tuning targets do not become task limits, and the retained instructions or a large recent exchange may exceed the target.

### MTP-257 — Default retained TUIKit parity and terminal lifecycle

Run this on Windows Terminal/PowerShell, a Linux terminal, and macOS Terminal; record the OS, terminal, and dimensions for each run.

1. Confirm `--tui` and `--tui=tuikit` both select TUIKit. Confirm `--tui=original`, `--tui=pretty`, empty/unknown selectors, and duplicate selectors fail before startup. Check MCP/auth precedence without creating a terminal UI.
2. Open a trusted solution with a deliberately delayed initial semantic load. Confirm the first splash paints before configuration or database loading starts. Complete required trust/solution choices above the retained splash; confirm their input never reaches the composer. Verify the splash remains visible across the solution-loading and semantic-loading handoff, including a delayed handoff and a resize between stages; the workspace must not flash through. Confirm the final splash closes when the composer becomes ready, and fatal loading failures remain until Enter, while Escape/Ctrl+C cancels immediately. Trigger malformed JSON, an invalid scalar type, a retired setting, and an out-of-range value in isolated configuration fixtures. Confirm the failure detail identifies the file or setting and the cause below the status list, followed by one blank line and the Enter/Esc confirmation; no status rows or total timer follow the confirmation. Repeat with overflowing history and at 40×12. Long errors at minimum size must explicitly indicate truncation; after Enter, confirm the complete bounded diagnostic is printed after terminal restoration. Observe timed snapshot capture, workspace opening, first compilation, monitoring, document reads, and final reconciliation. Successful rows freeze their durations and use the success role; unfinished, failed, or cancelled rows must not. Reticulating Splines completes after a random 500–1000 ms alongside loading and freezes its own duration; startup never waits for it. Check configuration, deployed/repository prompts, storage maintenance, model credentials/catalogs, MCP connections, memory, scratchpad, native/Claude/compatible skills, and extension configuration rows before repository loading. Confirm the original ASCII logo and tagline appear from the first startup frame. Confirm there is one overall timer labeled `Total startup`, without a redundant `Starting Threadsmith` row; individual operations still have their own timers and outcomes. With many completed rows, confirm automatic overflow preserves the logo above the list, active operations, total startup time, and the tips below the list; completed history must not push the logo or tips out of view. Observe tips rotating between one and two lines, both with short and overflowing history; the tip footer must reserve two lines when space allows, leaving its second line blank for a one-line tip so the progress list and timers do not shift. The startup modal may grow to 32 rows when the terminal allows it. At narrow/minimum dimensions, confirm the compact Threadsmith.NET name remains visible. No scrolling controls are added. Resize to 40×12 and confirm recent work/timers remain readable. Repeat with NO_COLOR and a custom theme; every operation retains a textual outcome. An unavailable optional integration must show its failed attempt and fallback, not success. Type and paste `hello` while the splash is active; confirm it is discarded and no run/model call or later submission results. Verify the solution/project filename appears in its loading row and remains there with `Completed` after success, without a separate `Remembered` header below the logo. Successful phase text stays only in the splash. After readiness, type `next draft` and confirm it remains editable and unsent. Test queued input separately during an external semantic refresh after startup.
3. Enter two lines using Ctrl+Enter. Confirm Ctrl+Enter inserts a newline and ordinary Enter moves the exact multiline text once into the retained transcript before submitting it. Verify the model request contains that text unchanged as the `current-user` message after sanitization. Repeat with multiline Unicode paste including combining marks and emoji, history, undo/redo, indentation, selection replacement, OS clipboard paste, and terminal bracketed paste.
4. Confirm the repository prompt and first input cell share the same composer row and the composer forms one contiguous surface without partial-width background blocks. At 80 x 24, confirm an up arrow appears on the composer's top border two character cells left of the upper-right corner. Click it: the composer, including its border, grows to 12 rows and shows a down arrow. Click again: it returns to its default eight-row height. Repeat at an odd terminal height; half-height rounds down. Keep a multiline Unicode draft and selection while toggling; neither text nor caret/selection should change. Press the arrow, drag, and release at the original position, including while resizing with the button held; no draft selection should result. At 80 x 24, start selecting transcript text around row 10, shrink to 80 x 18 while holding the button, then move and release over the repositioned composer; the draft caret and selection must remain unchanged. Confirm a fresh composer click still edits normally. At 40 x 18, confirm expansion leaves at least two output text rows visible. Shrink to 17 rows: confirm automatic collapse and no arrow; grow again: confirm the up arrow returns without automatic expansion. Resize below and above 40 x 12 without losing the draft. Confirm modal ownership and F12 terminal-native selection prevent toggling; test a read-only child view without making its composer editable. Repeat with a custom theme and NO_COLOR. Confirm the status footer occupies the final terminal row with no blank row beneath it, remains fixed while output scrolls, and has no protruding cell or scroll artifact at the right edge.
5. Open F1 help. Confirm it is a static list without a selection marker, arrow-key selection, or stray characters at the left edge; Esc closes it. Open model, reasoning, theme, repository/session, MCP, and retained-link selectors; confirm each clears the complete frame above the status row with no underlying characters visible at either edge. Verify F7 focus, F8 validated-link copying, F12 terminal-native selection handoff, and return to application mouse control.
6. Select text in the transcript and composer, then press Ctrl+C. Confirm the selected text reaches the clipboard and the process remains running. Clear all selection and press Ctrl+C; confirm normal cancellation/exit behavior. Repeat with F6 and Ctrl+Shift+C according to the displayed help.
7. Scroll up while a model run is active, let its answer finish, and confirm the ready prompt still shows an unseen-output notice at the start of the activity row at both 40 and 80 columns. Confirm F7 then End from the composer reveals the answer; with transcript focus the notice should say End. Verify resize below and above 40 x 12, F2 long option details, themes, and `NO_COLOR`. Run every Scenario AR workflow with the same scripted fixture and compare host outcomes. While output streams and a selector is open, verify the footer refreshes usage/context without moving focus or changing option IDs. Verify exact ordinary draft restoration after secondary/steering prompts and cancelled selections.
8. Submit an ordinary greeting and a repository request. Confirm both invoke the configured model after applicable semantic admission, neither reports `ChannelClosedException` or `channel has been closed`, and commands, reviews, trust, session, repository, model, reasoning, tool, mutation, and cancellation outcomes remain governed by the shared coordinator.
9. In a terminal that supports synchronized output, observe streaming and resize for intact frames; repeat in a terminal without that capability for the ordinary rendering fallback. Exit normally and via `/quit`, Ctrl+C, cancellation during a modal, startup failure, and render failure. Verify cooked input, echo, cursor, mouse reporting, bracketed paste, enhanced keyboard flags, synchronized-output mode, and alternate-screen restoration. Record the terminal and capability evidence for both cases.
10. Replay Markdown containing `<https://example.com/docs>`, a bare URL, adjacent labeled links to `https://example.com/docs#one` and `https://example.com/docs#two`, and table cells containing those links. Confirm autolinks preserve rendered Markdown and show their URL once. Confirm descriptive links display only their labels and support the terminal's native link-opening gesture when available; ordinary clicks/drags still select. Repeat after wrapping Unicode labels, scrolling, clearing the viewport, resizing, and opening a modal; blank or overlaid cells must not retain stale link targets. With unsupported native hyperlinks, F8 must still expose exact destinations. Repeat with `NO_COLOR` to confirm link support is independent of styling. Confirm both fragment targets appear separately in F8 and copy exactly, including after resizing tables between 120 and 40 columns. Email, relative, and unsafe-scheme links must remain inert.

Expected: TUIKit is the sole interactive frontend. Committed ordinary input remains visible once and is assembled as the exact `current-user` content; input is never silently discarded; retained rendering has no composer/help/footer artifacts; copy and newline keys match their documentation; shared host outcomes remain frontend-neutral; and every exit restores terminal state. Record observed results. A successful headless check is not a physical-terminal sign-off.

11. Delegate concurrent read-only tasks with shared context and different child context. Inspect selected and unselected child windows before completion. Confirm each transcript begins with its complete **Instructions** block, before response text, diagnostics, and tools; MAIN must contain no child instruction block. In a controlled pre-request failure/cancellation fixture, confirm **Assignment instructions** and the explicit model-not-prepared explanation occur before terminal details. Switch tabs, retry, replace a generation, and resize. Select and copy multiline Unicode instruction text; Markdown, URLs, and terminal controls must remain inert. Verify no duplicate block, no sibling/stale content, and explicit retention omissions. See [the workspace procedure](../operations/agent-workspace.md#verification-procedure).

### MTP-259 - TUIKit Command Palette and Autocomplete

Prerequisites: run `threadsmith --tui=tuikit` in a supported interactive terminal with a disposable repository. Record OS, terminal, dimensions, and theme. Repeat at 40 x 12, 80, 120, and 200 columns with default, configured, high-contrast, ASCII, and `NO_COLOR` styles. Include Linux/macOS and tmux/SSH where available.

1. Clear the ordinary draft and press F3. Search `reasoning effort`, navigate with arrows/PageUp/PageDown/Home/End, and confirm the selected usage/description. Press Enter and confirm `/reasoning` is inserted without opening a workflow or submitting. Append ` high`, then press Enter and compare with manually entering the same command.
2. Type `/rea`; accept with Tab, then repeat with Enter. Confirm one undo restores `/rea`, no space is appended, and submission history changes only after explicit submission. Press Escape on a visible list and wait through several repaint frames; confirm it stays dismissed until the destination changes. During an active run, dismissing discovery must not arm cancellation; the later run-cancellation chord still requires two Escape presses.
3. Exercise F3 cancellation using both F3 and Escape. Try exact names, arguments, leading spaces, prose, multiline paste, selection, secondary/steering prompts, and transcript focus. Confirm the draft is not replaced. Verify hidden-list Tab indentation, history, modified Enter, shifted selection, mouse caret movement, and undo/redo retain normal behavior.
4. Paste multiline Unicode into the palette query, then delete combining characters and emoji. Test 256-character and oversized queries, no matches followed by navigation and query replacement, Ctrl+A/Ctrl+C query copying, F6 detail copying, Ctrl+C with no selection, and F12 mouse handoff. Confirm query paste never enters the conversation draft and delayed clipboard results cannot reach a closed/replaced destination.
5. With suggestions visible near a wrapped/right-edge caret, resize smaller and larger. Confirm all shown names remain readable, selected rows remain distinct without color, the activity/status rows are untouched, and shrinking below 40 x 12 preserves drafts and blocks editing. Open another selector and verify it owns all input until closed.
6. Cancel a pending read or shut down with the palette open. Confirm no late completion changes a new prompt. Exercise normal quit, Ctrl+C, active-run cancellation, and forced render failure; verify terminal restoration. Open F1 at minimum height and scroll to the final help entries.

Expected: discovery only edits eligible command names; shared command execution begins only after separate submission. Exact drafts, focus, bounds, Unicode, themes, reserved rows, and terminal lifecycle remain intact. Record physical observations separately from headless test results.

### MTP-260 — Explicit memory operations and complete-input bounds

Prerequisites: a disposable trusted repository, working deployed embedding assets, a model/provider or scripted tool fixture, the retained TUIKit frontend, and headless access.

1. Ask the model to remember a focused preference. Capture its actual advertised `memories` schema and invocation; confirm only `action`, nullable/omitted `id`, and nullable/omitted `text`, with actions add/update/remove/list. Try unknown fields and invalid argument combinations.
2. Run `/memory remember <text>`, `/memory list`, `/memory inspect <id>`, `/memory update <id> <replacement>`, and `/memory forget <id>` in the retained frontend and headless adapter. Repeat removal, unknown-ID update, exact normalized duplicate add, unchanged update, and update duplicating another ID. Try `supersede`, `validate`, and old category/validity arguments. In the retained frontend, also open `/memory`; verify native Preferences, Situational, and Intelligence tabs. Include Intelligence-owned notes of both memory types and confirm both appear only in Intelligence. Verify wrapped ID/origin/text columns, Tab/arrow category navigation, keyboard and mouse scrolling, F2 full IDs, empty categories, and resizing down to 40×12. On each tab, select memories with Up/Down, edit with Enter/F4, and delete with Delete. Verify Ctrl+A/C/X/V, text-only paste, Delete, Insert/Overwrite, Unicode, and undo/redo. Save must be disabled initially and after undoing back to the original text. Verify Save Changes persists and refreshes the same tab; Cancel, No Changes and Escape discard edits without confirmation. Trigger a save failure and confirm the draft remains editable with an error. Close with Escape and confirm composer focus and draft restoration.
3. Test text at and beyond 2,000 sanitized characters and at/beyond 256 complete encoder tokens using the maintained tokenizer-boundary fixture. Inject failed/truncated embeddings on an otherwise valid write with capacity full.
4. Complete ordinary conversation, approval, successful mutation, rollback, failure, `/new`, and restart without explicit memory operations. Compare list/usage before and after.

Expected: only explicit operations change content. Duplicates/unchanged updates do not embed, evict, or renew usage/recency; unknown/conflicting updates preserve all entries; meaningful updates keep IDs and reset statistics. `supersede` corrects the same ID, while retired arguments return guidance. Complete-input failures leave the store intact. List/inspect are bounded and do not count as inclusion; vector components and note text do not appear in ordinary activity labels.

### MTP-261 — Hybrid retrieval, final inclusions, and continuation

Prerequisites: a disposable repository with notes covering exact identifiers, semantic paraphrases, corrected/opposing preferences, and unrelated topics; optional sanitized request capture and controlled provider/receipt-failure fixtures. Use deterministic embedding fixtures for exact below/equal/above-threshold assertions; natural-language examples alone cannot prove a cosine boundary.

1. Ask exact, paraphrased, short-follow-up, and unrelated questions. Inspect branch contributions, selected IDs, and final context; compare current steering with active task intent. Confirm zero to three relevant situational notes by default, plus applicable standing preferences regardless of query similarity, safe Unicode/punctuation handling, stable ties, and no frequency/origin boost.
2. Preview context, omit a note for token budget/sensitivity, cancel before dispatch, then actually submit. Repeat tool rounds/retries/resume. Confirm only final submitted content revisions increment once per run; inspection separates selection/inclusion from recorded/failed dispatch receipts. Inject receipt failure and confirm the model is not submitted twice.
3. Update and delete notes between tool rounds. Inspect the next canonical request and provider continuation generation; obsolete injected blocks must disappear while historical messages stay unchanged. Repeated unchanged rounds reuse embeddings/order and contain no scores/counters/timestamps in memory blocks.
4. Test `governed-memory`, `stateless`, disabled/denied `memories`, and zero context limit. Manual management remains available. During a long tool-driven request, trigger model-generated active-turn compaction and verify current instructions/recent evidence remain exact and no repository note is created.

5. With a recording reranker and controlled vectors, give below/equal-threshold notes the highest lexical ranks and exact/fuzzy concept matches; include an above-threshold semantic-only note. Confirm only above-threshold candidates reach inference, and rejected notes consume no comparison slots. Repeat with reranking disabled, missing, and failed. Change the threshold to `1` and back, reuse the query and turn, and verify successful/degraded caches cannot borrow independent-search results. Inspect separate semantic-threshold, semantic-unavailable, comparison-window, and result-limit outcomes.

Expected: mandatory semantic admission precedes ranking, reranking and limits; lexical evidence ranks admitted memories only. Recall respects policy, capacity and sensitivity; unrelated queries may return zero. Real provider submissions alone drive revision-fenced use. Updates/removals force correct reconstruction, and retired automatic snapshots never supply continuity after resume/clone.

### MTP-262 — Capacity, migration, and embedding fallback

Prerequisites: disposable repositories only; a legacy release/database with explicit manual entries plus automatic/inactive entries, including a long manual note; current release; SQLite tooling; the maintained controlled-clock capacity fixture.

1. Start the current release on the disposable legacy database. Record the integrity-checked `.pre-managed-memory-v10.*.backup` path. Compare IDs/text/times and confirm only active explicit manual provenance is imported, usage starts at zero, old repository tables are retired, and oversized manual text remains inspectable.
2. With default capacity, add until full, retry a duplicate, then add a new note. Lower capacity and rebind/restart. Use the controlled-clock fixture for seven-day protection, old frequent-but-unused notes, all-protected fallback, deterministic ties, concurrent additions, and capacity one.
3. Change or remove the deployed embedding assets in an isolated test installation; never substitute repository-supplied adapters/model paths. Confirm writes fail visibly, compatible-space rebuild attaches only to unchanged text, automatic situational recall is empty with semantic-unavailable diagnostics while readable standing preferences remain. Confirm explicit search retains lexical discovery and incomplete reconciliation cannot write. SQLite search failure omits situational memory, and cancellation leaves resumable state. Restore the verified installation and confirm a later turn recovers.
4. Restart/resume/clone and switch repositories. Verify retired automatic facts do not return, explicit notes remain repository-local, and migration does not repeat imports. Stop all users of the disposable database, preserve the newer state with SQLite backup, integrity-check the recorded pre-migration backup, and exercise SQLite restore into a disposable destination.

Expected: capacity is never exceeded and no failed write evicts content. Model/manual notes follow the same recency/frequency policy. Migration preserves valid manual intent without truncating long text; errors and degraded mode are truthful. Recovery is deliberate and SQLite-consistent, and a Git rollback alone never downgrades the database.

### MTP-263 — Anthropic discovery, credentials, and model selection

Prerequisites: a disposable repository, current build, trusted user Anthropic descriptor, and an operator-configured user secret. Never place the key in command arguments, logs, or the repository.

1. Start headlessly and interactively; inspect `/models status <provider-id>`, select a discovered model, and record safe model IDs/profile GUIDs. Confirm existing defaults remain unchanged until selection.
2. Refresh the provider, restart, and compare stable IDs, eligibility, freshness, and exclusion reasons. Confirm refresh alone does not mutate the current catalog.
3. Use isolated user-state fixtures for missing/invalid keys, expired cache, transient discovery failure, repository-only descriptors, unsafe cache paths, and unsupported metadata. Restore the normal key after the test.

Expected: direct API access uses only the configured eligible secret; status is actionable and credential-free. Authentication failure cannot activate stale models, transient discovery may use a valid stale snapshot, and repository configuration cannot replace trusted provider authority.

### MTP-264 — Anthropic thinking, tool rounds, and privacy

Prerequisites: a selected Anthropic model in a disposable repository, permission for a small billed test, and safe test files. Use controlled stream fixtures for failure/private-canary cases.

1. Ask an ordinary question, request two independent read-only tool operations, then request a task needing a second tool round. Confirm answers use both rounds and no tool executes before message completion.
2. Repeat with `/thinking off`, then `/thinking on`; use `--thinking on|off` headlessly. Change display between tool continuations without changing `/reasoning`. Exercise a supported effort level and verify unsupported `none` is rejected for a model that cannot disable reasoning.
3. Request a small code mutation, inspect and approve its exact proposal, then undo it through the governed pipeline. Exercise a delegated explorer and a model-assisted skill when configured.
4. Cancel during a tool round. Restart/resume and inspect logs/events/context using controlled signature/redaction canaries. Repeat malformed arguments, partial response, and oversized stream with the fixture provider.

Expected: exact tool-result correlation and host authority survive every round; display changes affect the next request without reissuing work. Private signed/redacted blocks and credentials never enter durable or raw-log output. Restart preserves ordinary conversation without restoring private replay; failure never duplicates effects.

### MTP-265 — Anthropic usage, cache behavior, and capacity

Prerequisites: a live selected model for a small repeated-prefix experiment and deterministic native fixtures for exact usage/failure assertions.

1. Submit two requests sharing a sufficiently long stable system/tool prefix within five minutes. Record only normalized usage, model identity, latency, and safe cache counters. Report a miss honestly; a live cache hit is not guaranteed.
2. With controlled counters, verify input 100 plus cache-write 200 plus cache-read 300 becomes total input 600. Verify cumulative output 10 then 25 is accounted as 25, and omitted counters stay unknown. Supply final `output_tokens_details.thinking_tokens`, then omit it and report zero in separate requests. Confirm reasoning appears only when reported, remains included in output, and never increases total tokens or cost a second time.
3. Exercise prepared native schemas and signed continuation near the context ceiling. Confirm conservative cold-write admission and an actionable capacity failure before network I/O when the required payload cannot fit.
4. Simulate transient HTTP failure before output, failure after partial output, a blocked read, and caller cancellation. Confirm one bounded host retry loop and one total deadline; then make another request through the shared transport to verify it remains usable.

Expected: observed costs distinguish ordinary/cache input and output without double-counting. Conservative estimates may reduce usable context; no signed content is compacted to force admission, missing usage is not invented, and retries never repeat observed output or tools.

## MTP-266 — Focused review invocation and compatibility

**Prerequisites:** Trusted disposable Git repository, eligible configured reviewer models, explicit comparison branch, application with verified review assets.

**Steps:** List/inspect skills; confirm `review` is the only maintained code-review package. Invoke `/skills use Maintained:review {"baseBranch":"main"}` after creating committed, staged, unstaged and untracked fixture changes. Exercise all five prompted reviewer roles through `delegate_agents` and a Claude-compatible package. Repeat with `maximumAgents` below five and at five, vary concurrency independently, and repeat with operational-limit enforcement disabled.

**Expected:** All five focused roles are accounted for when the request is admissible with existing model routing. A lower positive `maximumAgents` rejects the five-assignment call, while concurrency only queues admitted work. Ordinary outputs and permissions remain unchanged. Reviewers inspect one stable target and report whether tests or processes actually ran. The report uses fixed headings and explicit exclusions or partial coverage.

## MTP-267 — Remote and requirements review provenance

**PR retrieval:** Configure one GitHub.com and one Bitbucket Cloud account using user-owned Secrets (reuse MTP-227 trust checks). Ask naturally for the complete changed-file list and confirm `pr_fetch` uses required `kind:"inventory"`, follows provider inventory pagination internally, reports added/modified/removed/renamed files, performs the final metadata consistency check and makes no diff request. Review the same PR URL naturally and with `/skills use ... {"mode":"pullRequest","url":"..."}`; confirm the lead review makes one `kind:"diff"` call before delegation and supplies that evidence to the specialists. Confirm `pr_fetch` is absent from every child tool catalog. Test adapter default URL patterns, then custom `urlPatterns` for two accounts on the same host; confirm unique selection, ambiguity feedback for overlapping matches, no-match feedback and an explicit `provider` override. Repository config must not replace trusted patterns. Compare acquired files and hunks with the provider PR view, including a base-only Terraform change, rename, deletion and binary. Verify all five existing roles/report sections. Confirm inventory and diff calls have separate snapshot/cache identities, and neither input nor output exposes continuation cursors. Repeat an identical call in one model execution and confirm the shared corrective duplicate response. Refresh explicitly and verify the snapshot identity changes. Tighten tool/network permissions after acquisition and confirm cached reads fail. Exercise missing credentials, unsupported host, moving PR, bounded output and ESC–ESC during HTTP/child execution. Confirm ordinary correlated tool activities (MTP-270), no branch/working-tree writes, honest partial coverage, no branch-comparison fallback and fresh acquisition after operation end/resume. Live credentials must not enter fixtures or logs.

**Prerequisites:** Disposable invoking repository and authorized remote test branches, one with an explicit base; Markdown requirements with static and runtime criteria.

**Steps:** Review the remote branch with/without a base; repeat with requirements sourced from workspace and target. Move a remote branch during a running review, test a missing ref/authentication failure, cancel acquisition, and supply unsupported/missing requirements. Exercise special instructions with valid and nonexistent paths.

**Expected:** Captured commits and snapshot/change policy are explicit. No fallback target, local checkout/index/ref/config changes, downloaded-code execution or implicit submodule/LFS/skill activation occurs. Requirements identity is frozen and every explicit criterion appears with evidence/gaps. Runtime-only acceptance stays qualified. Input/acquisition failures precede reviewer launch.

**Limitations:** Real authenticated remote access and remote-host network policy require the operator's configured environment; deterministic fixtures do not substitute for credential integration.

## MTP-268 — Focused report publication and recovery

**Prerequisites:** Disposable repository; repeat with absent inbox, existing inbox, conflicting file, linked destination and a nonwritable inbox.

**Steps:** Invoke review interactively and headlessly with redirected output. Verify canonical report headings, escaped source text and optional criterion table. Interrupt before/after child completion and around report publication; explicitly resume. Retry a report whose destination was repaired.

**Expected:** An absent inbox yields canonical Markdown once and no directory creation. Existing authorized inbox yields one complete UTF-8 file and a concise receipt. Conflicts/links/unwritable destinations fail without silent fallback. Remote reviews use the invoking inbox. Started inference is never silently repeated; completed siblings survive and missing coverage stays explicit. Delivery retry needs no model calls and does not overwrite a different report or leave an apparently complete partial file.


## MTP-269 — Skills tree verification and availability

Prerequisites: a disposable repository with native and Claude-style skill fixtures, an authorized external skill policy, and the retained frontend. Use only fixture packages when testing bulk enablement, corruption, or revocation.

1. Run `/skills`. Expand Claude/Native and scope nodes; compare package counts with `/skills list`. Confirm opening does not verify packages or change policy.
2. Use F2 to inspect description, provenance, digest, and current verification details. Filter by a package name or scope; collapse and expand nested groups and verify selection remains usable after resizing.
3. Select an unverified maintained package, press F3, choose Verify, and confirm `[Maintained] enabled` appears immediately unless explicitly disabled. Verify a Claude package and confirm verification alone does not authorize it. Verify a filtered scope or format group and confirm only visible group members are touched.
4. Use Space on leaves and groups to enable/disable several packages without closing. Include a large Claude group with one unsupported package: check progress and the partial completion count, then press Space again and confirm every eligible member is disabled. A mixed group disables on Space; a wholly disabled group enables. Press Esc during a slow toggle batch: the current package finishes, remaining packages are skipped, and the tree stays usable with acknowledged state. Confirm actual outcomes after policy rejection, an invalid asset, or revocation; repair a fixture and verify it again. Confirm an explicitly disabled maintained package stays disabled after verification. Close with Esc and inspect the same states with `/skills list` and `/skills inspect`.
5. During a sufficiently slow verification, press Esc; confirm the operation stops, remaining group members are skipped, completed results remain, and the tree still accepts input. Change a selected catalog identity and refresh it through a controlled fixture; the old selection must request reopening instead of enabling new content.
6. Exercise `/skills list`, `/skills refresh`, `/skills verify`, `/skills enable`, `/skills disable`, and an existing workflow command. Recheck `/tools` filtered group toggles and MCP's individual authentication actions.

Expected: all outcomes use shared host commands and existing trust rules; failed/cancelled actions never appear as successful, unsigned Claude authorization remains explicit, and completed changes survive closing. Record physical terminal dimensions, theme, keyboard protocol, and resize/cancellation results separately from headless terminal checks.

## MTP-270 — Shared skill invocation activity

1. Launch an enabled skill with `/skills use`. Confirm one live `SKILLS` block uses the Tools/MCP activity component, with invocation identity and optional elapsed time, followed by one completion. Repeat `continue`, `resume`, failure, and cancellation.
2. Launch a skill through model-driven `invoke_skill`. Confirm internal phase progress joins its existing tool block without a duplicate skill block. Observe concurrent tool/MCP work; completion must preserve sibling activity.
3. Run an authorized remote branch comparison. Fetch progress must appear immediately, followed by ordinary `git_show` and `git_diff` tool activity during preparation. Confirm only source/base tips are fetched with depth one, no history/merge-base walk occurs, and changed files plus applicable instructions/requirements are captured.
4. Confirm reviewer agents appear in the existing tabs when their assignments are admitted, and child tool/skill progress uses the same activity projection. Genuine host-input waits must release activity ownership; internal preparation must remain running.
5. Run a skill requesting host input. Its live activity must yield to prompts, preserve outcome output, and join cancellation cleanup before session shutdown.

## MTP-271 — Ordered context usage inspector

**Prerequisites:** Disposable repository with root and nested `AGENTS.md`, two configured append files of noticeably different sizes, an eligible tool inventory with distinguishable schema sizes, and included/omitted memory fixtures. Use a deterministic provider fixture for exact request/accounting assertions and a configured provider for a small physical-terminal smoke check. Use only disposable files/tools for adjustment experiments.

1. Before the first model request, run `/context map` and verify an unavailable message. Submit a request scoped to the nested instructions with several conversation/tool exchanges, then open the map. Compare its source/container ordering and inclusion with the fixture's prepared request. Confirm both append paths and applicable instruction paths appear, and a deduplicated source is counted once.
2. At a large terminal size, verify a two-pane modal with native horizontal charts, capacity progress, readable token values, and a fixed category summary. Scroll the flat stack of individual sources in prepared order; confirm no nested groups, duplicate parent totals, or empty entries appear. Identify expensive tools, memories, instruction/append files and conversation entries directly. Verify the right-hand summary retains larger category groups and their totals against the fixture, including wrappers, separate tools/output schema, and provider overhead. Confirm category percentages use input as the denominator and overall utilization uses the captured model window.
3. Generate another tool round, a correction, and sufficient history for compaction. Reopen after each prepared primary request. Confirm request identity/total/window match the primary context indicator, the active summary replaces removed history, and child/auxiliary requests do not displace the inspected primary context. Repeat with a fixture failure/cancellation before provider submission and verify that preparation is not labeled as a successful submission.
4. In the disposable fixture, shorten the large instruction file or disable a tool through its existing workflow. Reopen without a new model request and confirm the captured snapshot is unchanged. Submit another request and verify the expected source/tool contribution changes; the inspector itself must not apply an edit, toggle, retrieval, or context rebuild.
5. With an ongoing request, open and navigate the modal while tool events and completion occur. Verify stable captured rows, continued execution, and a newer snapshot on reopen. Exercise arrows, PageUp/PageDown, Home/End, Tab category/order switching, Esc, existing Ctrl+C interruption, and F12/mouse wheel where supported. Confirm Enter/Left/Right do not expand or collapse rows. Check preserved composer draft/focus and shutdown cleanup.
6. Resize through 160x50, 120x35, 80x24, 40x12, and below minimum. Test current themes, long/CJK/combining-character paths, terminal-control labels, and a large metadata fixture. Confirm readable adaptive layout, safe labels, stable bar scale during scrolling, unchanged sidebar totals, and no unbounded off-screen surface. Recheck an ordinary existing modal's size/behavior.
7. Start a new session, clone/resume, change the selected model after capture, and exercise unavailable/evicted metadata. Confirm captured identity/limits remain honest and historical prompt bodies are not loaded to reconstruct the chart. Verify existing `/context`, `mode`, `inspect`, and `compact` behavior.

8. With application mouse capture enabled, double-click the top-right Context meter on MAIN and compare with `/context map`. Repeat on the label, bar, percentage/capacity, and compact form after resizing. Verify one shared invocation/modal, including an unavailable snapshot, active execution, and a nonempty unsent draft. Close and confirm the draft is unchanged and no gesture became model input or steering. Try a single click, right-button double-click, drag, outside click, and triple-click; these must not open an extra dialog. Disable capture with F12 and verify terminal-owned selection remains available. Confirm existing modals/startup block the gesture and child meters never open unrelated MAIN accounting.

**Expected:** The user can identify which included files, tools, and conversation components explain the primary context usage. The slash command and Context-meter double-click share one inspector path. All leaf/category/input totals reconcile in the request's stated estimation basis. Inspection is read-only, metadata-only, and responsive while normal work continues; private replay has size-only attribution and ordinary context admission/cumulative accounting remain unchanged.

**Limitations:** Token sizes remain estimates. A provider's hidden ordering between separate request fields is not observable, and private replay content must not be displayed. Record terminal dimensions, OS, theme, input protocol, provider, and physical resize/mouse/cancellation evidence separately from deterministic headless results; missing provider/terminal environments remain unassessed.

### MTP-272 - Jira scoped/unscoped reads and visible output

**Prerequisites:** Disposable authorized Jira Cloud test issue with non-sensitive rich description content; trusted user configuration for one scoped API token with classic `read:jira-work` and cloud ID, one API token without scopes, standard Secrets references, network allowlists, and permission for small live requests. When available, configure an organization custom-domain browse alias. Never place token values or private ticket text in configuration, commands, fixtures, logs or this record.

1. Enable **Jira** through `/tools` and accept its outbound consent. Read the test issue by key through the scoped account, then in a separate user operation paste Jira's actual copied standard browse link. Confirm the request uses the gateway/cloud ID, returns current identity and description, and the account has only required browse/issue-security access.
2. Repeat through the unscoped account by key and actual copied browse link. Confirm the request uses the configured tenant directly and never tries the gateway. If a real custom-domain alias is available, paste its actual copied `/browse/{key}` link and confirm Threadsmith still contacts only the configured API authority and returns the canonical `siteUrl` browse link. Record unavailable alias infrastructure as unassessed.
3. Observe main and permitted child-agent output during success, denial, timeout and cancellation. Confirm each block retains `read`, requested/current key as applicable, account and outcome/duration, while summary, description, raw ADF, email and secret reference remain absent. Ask "Show me the ticket description" and confirm the normal answer contains the readable body plus any limitations without another operation kind.
4. Use a test description containing headings, nested lists, code, table, panel, status/date, link, card/media and unsupported content. Compare readable text and omission markers with Jira. Lower body and runtime output limits in disposable trusted configuration, restart, and confirm a usable Unicode-safe prefix with `bodyComplete:false`, limitation codes and visible truncation; restore limits. Exceed the response bound with a fixture rather than private live data and confirm explicit failure.
5. Replace the test token behind the same logical reference according to the configured Secrets provider's refresh semantics, then make a new permitted read. Confirm the replacement works and the old token is not reused. Revoke a disposable credential and verify sanitized authentication failure without token inference, endpoint fallback or raw Jira response details; restore a valid credential.
6. Exercise invalid future/numeric kinds, unsupported board/search/API URLs, lookalike hosts, account ambiguity and provider/site mismatch. Confirm local actionable rejection and no credential/API request. Inspect events, diagnostics, raw-model logging policy and support-bundle output with canaries; credentials and authorization values must remain absent from ordinary evidence.

**Expected:** Both declared token modes read the same authorized Jira issue through fixed trusted authorities and the common governed tool lifecycle. URL parsing is local, progress is useful but content-free, requested assistant display works, rich/partial evidence is honest, and no search or mutation capability is exposed.

**Limitations:** Live Atlassian account, token-expiry timing, organization custom-domain and physical-terminal evidence require operator environments. Deterministic handlers cover exact routing, error and rotation behavior but do not substitute for these live rows; unavailable rows remain explicitly unassessed.

### MTP-273 — Incremental approved-plan execution — Retired

**Retired.** Tranche and completion-tool execution was removed. Use MTP-160, MTP-164 and MTP-241 for ordinary direct editing, recovery and advisory feedback.

### MTP-274 - Session scratchpad lifecycle and authority

**Prerequisites:** Disposable repositories with configurable user and repository settings, and retained TUIKit and headless surfaces. Use only disposable contents because every scratchpad child is intentionally deleted.

1. Start with `scratchpad.enabled` absent and explicitly `false`; confirm no directory work, model guidance, or special file-tool authority. Set it to `true` and confirm only `.threadsmith/.scratchpad` is created. Verify session/CLI precedence and explicit false disabling. With `.threadsmith/.scratchpad/` in repository `.gitignore`, confirm quiet activation; with no rule, a negation, or only `.git/info/exclude`, confirm a warning, no activation, and no startup deletion of pre-existing contents.
2. Put nested, hidden, and read-only files plus a directory link in the scratchpad. Restart, run `/new`, and shut down in separate runs; confirm every child is removed, the root remains, and link targets outside the root remain unchanged. Interrupt the process before graceful shutdown and confirm the next startup clears the residue before model use.
3. Set legacy `scratchpad.path` to a disposable external directory or another repository directory. Confirm no warning, no activation unless the boolean is independently enabled, and no deletion at the old path. Replace `.threadsmith` or `.threadsmith/.scratchpad` with a directory link and confirm no external creation or deletion. Exercise prohibited paths and root replacement between lifecycle boundaries. Confirm cleanup preserves adjacent configuration, secrets, Git metadata, and other Threadsmith state.
4. At each repository trust level, use built-in `write_file` for eligible text beneath the active scratchpad and confirm no approval prompt. Confirm overwrite, extension, size, reserved-name, atomic-write, cancellation, and link checks still apply. Verify built-in `read_file` and `search`, including managed search fallback over an ignored in-repository scratchpad. Explicitly list the scratchpad and a nested directory with `list_files`; confirm scratchpad-root-relative paths and bounded results. Verify ordinary repository listings omit scratchpad contents, and explicit tool denials still block listing. Confirm sibling-prefix escapes, mutation, Git, implicit process grants, MCP, extensions, and same-ID lookalikes receive no scratchpad authority or listing disclosure.
5. Disable, deny, omit from the allowlist, or require approval for `write_file`; start a new session and confirm scratchpad remains configured but is absent from model context and inaccessible through all four file tools. Disable `write_file` during an active session and confirm immediate revocation without mid-session reactivation; run `/new` after re-enabling and confirm a fresh capability.
6. Open a second repository with different scratchpad enablement and tool settings. Confirm cleanup and warnings apply to the destination, tool invocations use destination configuration, and a forced late repository-open failure restores the original repository capability. Check `/new` and repository-open warnings in TUIKit and headless output. Inspect context provenance and confirm `System-Scratchpad.md` appears exactly once only while active, including child requests only when all four exact built-ins are assigned.

7. Enable `csharp_script` at automation trust. From an unrelated checkout, read the installed reference using its advertised path. Stream a large scratchpad log, write/append text and binary outputs, and inspect the saved `.csx`. Verify ordinary absolute repository reads and a trusted `tools.readFile.allowedFolders` input grant; deny unconfigured/prohibited inputs, links, Python output, and every non-scratchpad write. Verify the same restrictions for an eligible child.
8. Cancel a running script and confirm process exit precedes shutdown cleanup; reject `/new` and repository changes during active work without deleting files. Run a permitted process with a scratchpad working directory and check its temporary environment. With `csharp_script` disabled, confirm guidance asks for enablement without suggesting Python or another interpreter.

**Expected:** Scratchpad storage is disabled by default, transient at every lifecycle boundary, and never broadens general repository trust. The compiled file tools and authorized C# host receive scoped access; process working-directory selection retains execution gates, activation warnings are visible, and repository/configuration transitions cannot retain stale paths or contents.

**Limitations:** Symbolic-link and junction cases require an operating system and account permitted to create them. Abrupt power loss cannot be synchronized deterministically; process termination followed by startup covers recovery behavior without claiming crash-atomic deletion.

### MTP-275 - Effective configuration preflight

1. Run headless `/models preflight` with `--set:headless:preflight:roles=explorer,bugReviewer`; inspect the JSON identities, reasoning, sources, and trusted-catalog flags against the active repository preference and trusted role mappings.
2. Add `--set:headless:preflight:expect:parent:reasoningLevel=<different-supported-level>` to a normal live request. Verify exit 2 and no provider request. Repeat with a mismatched child provider and an unknown assertion field.
3. Supply matching expectations and verify a single preflight report precedes the normal request. Confirm the check does not rewrite repository preferences. Cancel startup and verify exit 130.

**Expected:** effective values are reported through shared selection policy, and failed assertions prevent request submission.

### MTP-276 — Memory reconciliation and superseding

Prerequisites: disposable repository, deployed local models, tool-capable provider, reconciliation enabled with recorded candidate limits.

1. Through the real model tool and manual commands, create a situational note and a standing preference. List their IDs/revisions and verify relevant context; standing preferences also appear on unrelated non-Stateless turns.
2. Ask the model to save a similar correction. Inspect the actual `memories` call/result: `reconciliationRequired`, no new row/eviction, current candidate text/ID/revision. Have it update that ID with expectedRevision; verify revision advances, replacement text appears in context and no duplicate remains. Repeat for both types and manually.
3. Repeat with a related but distinct note and explicit current id/revision confirmations. Verify one new entry and an unchanged original. Change a candidate after the response and retry the old confirmation; expect a fresh collision. Add another candidate concurrently; expect a refreshed decision or bounded conflict.
4. Supply concepts with a proposed add that misses text discovery; exercise exact/fuzzy concept matches using `Reconciliation:Concepts` and verify full proposed-text scores order candidates independently of recall settings for caller review. Cancel/fail required inference and overflow a complete model-pair window at capacity one. Verify no write/eviction. Exercise duplicate no-ops, kind/concept changes and clearing, stale update revisions, bounded candidate omissions and both removal paths. Removed notes must leave subsequent context.

Expected: the host exposes the decision and the model/user chooses superseding or distinctness; successful superseding replaces the same ID. Normal policy, lifecycle events, cancellation and receipt accounting remain intact.

### MTP-277 — Progressive concept recall and native deployment

1. Exercise ordinary tool continuations with concept recall enabled and disabled.
2. Verify signed provider tool-use/tool-result correlation survives memory inclusion.
3. Revise/remove a memory and verify append-only current snapshots preserve earlier replay prefixes.
4. Start another ordinary run and verify concepts reset. Within a run, accumulate concepts and steer to a different subject; earlier selections must not reserve slots against newly relevant memories.
5. Verify native deployed prompt assets and bounded memory authority.
6. With onboarded intelligence enabled, disable ordinary concepts and enable intelligence concepts. Emit a relevant native tool hint and inspect the next request and both partition diagnostics. Intelligence history refresh may rebuild provider history; completed tool-call/result correlation must survive.
7. Stage the pinned local models and run the opt-in local reranker tests. Verify long-question recall retains opening/closing current instruction sentences ahead of old task context, semantically admitted concept-assisted targets reach reranking while concept-only targets never do, and original/used question counts are visible. Verify full pairs through 512 tokens, explicit Prior-mode overflow fallback for oversized memories, no reconciliation writes on incomplete comparisons, and configured comparison windows spanning multiple eight-pair batches.
8. In a disposable repository, add a retired `Scoring` block to each recall/reconciliation route in turn. Confirm configuration is rejected with removal guidance and no replacement snapshot is published. Remove the block and verify baseline hybrid retrieval, optional reranker ordering, and per-route result/comparison limits. Fail reranking: only semantically admitted automatic hybrid recall remains available. Concept-only explicit-search/reconciliation candidates are deferred, and incomplete reconciliation cannot authorize a write. Preserve standing preferences and exact duplicate handling. The [historical weighted evaluation](../operations/weighted-memory-scoring-evaluation.md) records the removed experiment only.

### MTP-278 — Repository intelligence lifecycle and context

**Prerequisites:** Disposable repository with ordinary notes/preferences, deployed embedding/reranker assets, a tool-capable provider, and a second Git worktree for commit checks. Record provider/profile and reasoning; use GPT 6.1 Sol at medium for the provider-backed checks when available. Keep raw logs in a disposable location.

1. Confirm `/intelligence status` starts disabled. Enable without onboarding and verify no model request or memories. Onboard through the command; inspect ordinary and intelligence IDs/text/vectors separately. Re-onboard successfully and cancel a replacement after prepared writes; only successful completion may replace intelligence.
2. Set each ownership capacity, recall limit, and semantic minimum independently, including zero intelligence recall and minimum `1` for each partition in turn. Confirm lexical/concept matches cannot bypass either partition's strict semantic minimum and unavailable semantic scoring yields no automatic situational recall. Explicit intelligence search, reconciliation, and standing preferences retain their existing behavior. Exercise same-text entries across partitions and cross-partition reconciliation. Verify ordinary IDs/text/vectors survive intelligence capacity eviction and replacement, and the reverse for ordinary eviction.
3. Edit, add, delete and rename cited and uncited files externally. Confirm subsequent actual requests and the context viewer display dirty/unknown support warnings without re-embedding unchanged text or reading source during recall. Disable between rounds and confirm the next request omits intelligence and enabled-only guidance. Manual list/inspect retains preserved entries; ordinary model list hides them.
4. Refresh pending work and edit/commit while collection runs. Inspect pending paths afterward: only acknowledged paths through the checkpoint clear. A commit observed after that checkpoint remains eligible for another refresh. With commit refresh enabled, exercise external commits, amended commits and linked worktrees; checkout/reset/reference maintenance must not queue work. Verify idle admission preserves active requests and typed drafts.
5. Stop/restart while files change, then confirm uncertain provenance and background gap recovery. Using a controlled watcher/persistence-failure fixture, verify a visible fault disables intelligence without disabling ordinary memories or semantic observation. Correct the cause and explicitly enable. Cancel active collection on disable, repository switch and shutdown; confirm workers and inference stop.
6. Confirm memory output uses one heading per category, blank lines between memory bullets, and nested supporting-file lists, with no repeated retrieval or budget rationale. Check intelligence, situational memories, and standing preferences in both interactive and headless output. Toggle `ShowMemoryOutput` and inspect the same actual request. All included categories and warnings remain in the Memories view; omitted candidates are not presented as injected. Include terminal-control canaries in a disposable note and confirm literal escaped display in headless and interactive output. Archeology should use relevant current source/history without source or memory writes.

**Expected:** One shared storage/search/model/tool/presentation path, independent ownership capacities, transactional publication, advisory warnings, current continuation state and no late automatic-refresh suppression.

**Limitations:** Automatic detection recognizes validated standard reflog creation records. Clients suppressing reflogs or using custom messages may be missed; manually refresh those cases. Filesystem observation is eventual and gaps remain visible. Full interactive draft/modal timing, platform-specific worktree behavior, and controlled fault/persistence failures require their corresponding environments; record unassessed cases explicitly.

## MTP-MEMORY-ROUTING — Intelligence routing and concept eligibility

**Prerequisites:** Disposable onboarded repository with standing preferences, tagged/untagged situational entries and intelligence; enabled native tools and inference assets. Preserve original configuration. Use [routing settings](../operations/memory-intelligence-routing.md).

1. Set master true, automatic recall false, filter Off. Submit a relevant request and inspect the actual submitted context. Verify all preference text/order and ordinary situational context, with no automatically injected intelligence. Request `memories search` with a focused query and ownership intelligence; inspect IDs, supports, freshness, completeness and omissions.
2. Repeat with master false, with an uncollected repository, and with a controlled monitoring fault. Verify distinct disabled/not_collected/error states; no automatic collection or writes. Reject ordinary ownership, arbitrary repository arguments and oversized queries.
3. Compare identical fixed inputs in Off and Shadow, then opt into Enforce. Use exact matches, tagged mismatches, untagged entries and typo-only matches. Inspect pre-comparison eligibility reasons and actual prompt text. Preferences must remain complete and ordered; exact agreement cannot force relevance or bypass incomplete comparisons.
4. Exercise the initial round, admitted successful/failed calls, denied calls, multiple different hint origins, steering and a new run. Confirm current-epoch hints only, conservative missing/mixed fallback, and no prior-run carryover. Repeat with candidate expansion disabled.
5. Publish onboarding with automatic recall explicitly false. Verify it remains false. Restore true and Off; verify legacy automatic intelligence returns without data migration. Revert the disposable configuration afterward.

**Expected:** Independent automatic/tool routes and unchanged preference/reconciliation contracts. Empty search never starts collection. Do not infer real recall quality from these branch checks.

**Limitations:** Provider-backed steering timing, captured real concept coverage, and held-out recall/latency evaluation require their own evidence; record unassessed cases.

## MTP-REPO-TOOLS — Shared repository tool availability and bounded investigation

**Prerequisites:** A disposable onboarded Git repository, a model supporting native tools, and intelligence automatic recall disabled.

1. Open Tools with intelligence disabled. Verify both repository rows show the shared disabled reason and actual model requests omit them. Enable either row; verify both refresh, automatic recall stays off, and no onboarding begins.
2. Disable ordinary memories. Ask a focused stored-intelligence question, then a focused historical question. Inspect actual requests, child activity, Git/query calls, evidence references, usage, omissions and the single parent result.
3. Deny a history reader and a repository path, then repeat with a question asking to escape roots or enable collection. Verify the denied operation never executes.
4. Disable intelligence during an active investigation. Verify cancellation reaches the child and no work continues after completion. Re-enable and verify another investigation can start; explicit denials remain unchanged.
5. Inspect a historical memory-search transcript and resume a pending legacy call if available. Verify old results remain readable and the pending call receives migration guidance without executing search.

**Limits:** A bounded investigation can be partial. Missing evidence does not prove no relevant history exists. Run these steps only in the disposable repository; no production feature activation is required for implementation verification.

## MTP-PROMPT-OVERRIDES - Repository and receiving-model prompt overrides

**Prerequisites:** Two disposable checkout paths, their existing user repository keys, two configured model profiles with known GUIDs, and access to actual submitted requests through a controlled capturing provider or privileged raw-model logs. Follow [override paths and precedence](../operations/prompts.md#repository-and-model-overrides). Keep credentials and private data out of fixture prose and logs.

1. With no override folders, start and submit a request. Compare the shipped policy and tool descriptions; confirm no override folder or `permissions.json` was created by discovery.
2. Copy a no-token system/description file into the application all-model root. Add its application model, user all-model, and user model counterparts with distinct harmless markers. Restart or `/open <path>` after each change and inspect the actual request. Verify the five-level order independently for two files. Only copied files may change; removing each winner restores the next fallback.
3. Give parent A and child B distinct role/tool-description markers. Delegate to B and inspect the child request and normal child progress. Repeat with concurrent children on A/B, a helper procedure, and context compaction on B. The actual receiving profile controls every request; the parent continues using A. Where a controlled capacity fixture permits fallback, verify newly selected text is sized before dispatch. Rename a profile and verify its GUID directory still applies.
4. Edit a selected file during a run. Verify current and later requests keep cached content until restart/reopen. Reopen and inspect new content; where a controlled in-flight fixture is available, verify its old captured view remains stable. Remove the last replacement and verify shipped fallback.
5. Place a duplicate tree inside the checkout and a same-named second checkout at another path. Confirm checkout-local files are ignored and repository switching uses the second checkout's distinct key. Where filesystem capabilities permit, point an override file or managed directory at checkout content and verify rejection without reading its body.
6. Independently introduce missing/unknown template markers, invalid UTF-8, NUL, and oversized replacements. Verify an actionable file path without body/secret leakage, no silent fallback from the invalid selected file, and retention of the prior binding after failed/cancelled reopen. Correct the file and verify a later reopen succeeds. Unknown files must not become addressable prompt assets.
7. Verify the ordinary direct writer and source-edit path still protect user/application override storage under existing configuration policy. Edited wording must not enable tools, alter schema structure, approve mutations, or widen authority. No prompt activation approval should appear.

**Evidence:** Record the receiving profile IDs, winning paths, submitted markers, reload boundaries, and unavailable link/cancellation fixtures. Record Windows, macOS, and Linux separately. Protect and delete privileged raw logs after review.

## MTP-ASK-USER - Terminal clarification and attention

**Prerequisites:** An interactive Threadsmith host, disposable session, deliberate enablement through `/tools` plus ordinary policy allowing `ask_user`, and a material ambiguity. Verify the default-off Tools entry first and restore disabled after the test. Record OS, terminal emulator, terminal dimensions, and model/provider path.

1. Verify the exact heading The Assistant Has a Question and one blank line. Test arrows, Space and digits, including eight model choices plus ninth Other. Only Other reveals free text; no-choice questions show it directly. Enter submits from choices/editor. Pasted newlines must not submit, and digits in the editor must stay text. Check multiple questions, missing-answer feedback, full F2 details, narrow sizes and resize.
2. Escape from choices, Other editor and details must decline with The user declined to answer and resume once. Repeat with explicit Cancel and F5. Confirm the composer becomes usable and F4 cannot resurrect the request. Test late clipboard completion, Unicode and required-answer validation.
3. Exercise a web approval followed by a question; verify one modal input owner. Open the context map during a run, then trigger a question: the map must remain usable and the question must appear after it closes without shutting down the frontend. Repeat with the question first and with cancellation while queued. Verify nested memory editors still open and return to their parent modal. Cancel the active run and switch session/repository through the existing transition; late answers cannot resume the former run.
4. With host audio off, verify no bell. Enable `tui:questions:audio=bell`, repaint/resize repeatedly, then use F10. Verify one initial cue and no repeated/muted cue. Record muted/flashing/ignored behavior rather than assuming audible delivery.
5. Restart while pending and after accepting an answer before delivery where a test fixture permits it. Verify Interrupted history and no effects or automatic provider continuation.

**Evidence:** Record actual Windows/macOS/Linux terminal and SSH/tmux checks separately. Native notifications are deferred. Do not claim screen-reader support or cross-platform validation without running those checks.

Approval-modal regression: use a benign long unbroken URL prompt without fetching it. Verify wrapped origin/path text, F2 full details and PgUp/PgDn scroll, 40x12/80x24/160x40 dimensions and resize, unchanged Deny/approval selection, and a wider frame only where margins permit. Query-value redaction remains unchanged.

Grouped model-picker paging: at 60x15, use a catalog with forty models split into twenty provider groups. Press PageDown repeatedly from the first model to the last, then PageUp back to the first. Confirm every model appears on at least one page in each direction and headings never become selectable. Repeat after filtering, resizing, and with an ungrouped list.

## MTP-OPENROUTER — Manual provider compatibility

Rate-limit regression (all four provider integrations): with a controlled provider fixture, return HTTP 429, 503/529, or a protocol-native busy error before success. Verify the default 15-second busy window, unchanged increasing backoff, and one “Model provider is currently busy ... please wait” notice with a line break before and after it and the failure diagnostic text role. Persistent throttling must not display the terminal `[TransientProvider]` error before expiry. Repeat with `retryBusyTimeoutSeconds` set to 0, 1, and 30; `retryMaxAttempts` set to 1 must not shorten a nonzero busy window. Include a retry stalled before headers, an oversized `Retry-After`, reasoning-only partial output, shorter overall request deadlines, and cancellation during backoff. Verify no busy notice when busy retries are disabled, no automatic replay after committed answer/tool output, continued streaming after recovery, no notice in model history, and the notice in the correct child pane for delegated requests. Record actual terminal checks separately from automated fixture results.

**Prerequisites:** An explicitly selected manual OpenRouter profile, verified endpoint metadata, a bounded API key in the existing user secret store, and a disposable repository. Record the exact model slug, upstream routing slug and expected response provider name.

1. Keep the existing catalog unchanged. Select the profile with `/models`; inspect `/reasoning` and choose each declared level, including off where supported. Verify the request targets `/api/v1/responses` with native input items, `store: false`, no `previous_response_id`, and no Chat Completions envelope. Inspect only safe request metadata, never credentials or private reasoning.
2. Ask for plain text, then request two successive repository inspections through ordinary host tools and a genuine follow-up. Verify one execution per tool, visible progress, and successful continuation.
3. Repeat with reasoning display hidden. Verify the same tool behavior without reasoning text in presentation or raw logs.
4. Cancel during response reading and after a tool completes. Start a fresh turn; verify no prior tool is repeated to recover an interrupted exchange.
5. For declared image support, inspect an existing PNG/JPEG through the normal file tool. For explicit cache support, repeat an unchanged prefix and compare reported cold/warm cache counters. Missing counters are unavailable, not proof of a hit.
6. Exercise a delegated role assigned to the trusted OpenRouter profile. Verify normal child progress, usage, completion and cancellation.
7. Record reported token usage, charge provenance and limitations. Never capture credentials, signatures or encrypted reasoning. Do not infer remote compatibility from fixture tests or Windows results from other platforms.

8. Replace scalar routing fields with `upstreams` entries for Azure and OpenAI. Restart. Inspect safe routing metadata for identical ordered `order` and `only` arrays, `allow_fallbacks: true`, and `require_parameters: true`. One entry must disable fallback. Do not require an outage or a live provider switch. Record cross-upstream reasoning compatibility as unverified unless observed.
9. Use a fixture with `error_type: provider_unavailable` or `provider_overloaded`, available usage, and an explanatory message. Confirm bounded retries and preserved charges before output. After visible output, confirm no resubmission. Confirm the final rejection reaches the current run or child pane.

**Expected:** Existing model selection, policy, tools, privacy, cancellation and usage paths remain authoritative. Unsupported capabilities fail before submission or through established correction handling. Live evidence is specific to the exact configured endpoint.


## MTP-PROVIDER-ERRORS — Provider failure messages

Use controlled fixtures for OpenAI-compatible, Anthropic, and Codex. No live outage is required.

1. Return structured HTTP and stream errors with a message, code or type, request ID, and credential canary.
2. Check parent and child runs, headless diagnostics, and the raw exchange failure log. Keep the explanation and safe identifiers. Remove the active credential and sanitizer-recognized secrets. Exclude private reasoning and request bodies.
3. Return malformed and oversized error bodies. Confirm a status-based fallback and an unreadable or truncated marker. Check chunked error details and a stalled known-length error body. Confirm recovery from HTTP status with an unavailable-body marker after the bounded diagnostic read.
4. Confirm cancellation stops reads and backoff. Confirm visible answer or tool output prevents resubmission.

**Expected:** The existing failure path displays useful safe provider details without a new renderer or retry framework.

## MTP-FENCED-COPY-01 — Bordered fenced content and clipboard action

**Prerequisites:** Use a build with bordered fenced content, a deterministic answer fixture, and harmless sample content. Record OS, terminal, theme, clipboard transport, and terminal clipboard policy. Test Windows, Linux and macOS where available. Mark missing environments unverified.

1. Render prose, JSON, YAML, XML, CSV, logs, Markdown, C#, mixed text, invalid structured data, unknown-type, unlabeled, empty, multiple, nested and unclosed fenced blocks. Confirm the type label, rounded frame, body, and top-right inset Copy control. Include a fence as the first block of ordered and unordered list items. Confirm the marker appears on the header and the other frame rows align under it. Repeat with the theme's `ui.fencedCodeAscii: true` setting and NO_COLOR.
2. Click Copy for each nonempty supported block. Paste into an independent local text editor. Compare tabs, spaces, blank lines, Unicode and line endings with the fixture body. Confirm no fence, language label, frame or soft-wrap text is copied. Check the transport status wording.
3. Scroll and resize before each click. Use a narrow window, a long label and a long line. Confirm no overlapping controls or stale hit areas. Restore width and repeat. Select body text and activate Copy through keyboard focus.
4. Use an unsupported backend and a terminal policy that rejects clipboard writes. Exercise configured byte limits with multibyte text. Confirm unavailable controls are skipped by Ctrl+Up/Down and do not intercept Enter when a script disclosure is visible. Confirm write failures are explicit; no false full-copy success.
5. Use small transcript retention and chunk limits. Evict a block, close child output, replace the session and restore prior answers. Confirm correct ownership and no stale copy. Verify script-source controls and ordinary output remain usable.
6. Compare source mode and headless output with the fixture. Confirm the new display does not rewrite stored or raw model output. Record automated results separately from physical-terminal results.

**Expected:** The box and action remain readable and correctly bound. Explicit copy preserves the admitted body within policy. Unsupported or incomplete copy is never reported as successful.
