# Interactive Terminal Commands and Keys

Bare `--tui` and `--tui=tuikit` launch the retained TUIKit frontend.

## Default TUIKit frontend

- `Enter`: accept a highlighted command suggestion when visible; otherwise submit the current composer text. A committed ordinary entry moves into the retained transcript before the composer clears. During a turn on MAIN, Enter requests one steering pause at the next safe model/tool boundary; repeated presses reuse the pending request. Startup input is discarded while the timed loading splash owns the screen.
- `Ctrl+Enter`: insert a newline without submitting.
- Composer border `↑` / `↓`: click the arrow two cells left of the upper-right corner to expand the composer to half the terminal height (rounded down), or restore its default height. Expansion preserves the draft and selection and leaves at least two output text rows visible. The arrow hides when the terminal is too small or half-height would not increase the composer size. Shrinking into that state collapses it; growing restores the up arrow without automatically expanding. Modals and F12 terminal-native mouse selection block this control.
- `Ctrl+V` or `Shift+Insert`: paste clipboard text into the composer as one operation.
- `Ctrl+C`: copy selected transcript or composer text. When no text is selected, exit or cancel through Threadsmith's normal cancellation path.
- `Ctrl+Shift+C`: copy the complete composer draft.
- `Esc Esc`: while a conversation run is active, cooperatively cancel it when both unmodified Escape presses occur within 850 ms.
- `Ctrl+T`: on an empty composer, toggle live streaming of future sanitized reasoning. Reasoning streaming is off by default.
- `Ctrl+Alt+Y`: toggle session-only YOLO permission bypass while idle in the ordinary MAIN composer. Active turns, secondary input, and modals reject the shortcut; it is never queued for later. Enabled/disabled confirmations and rejected-toggle feedback appear as transient TUIKit toasts, not as output-pane border notices. Both enhanced keyboard events and legacy ESC + Ctrl+Y input are supported. A right-aligned `YOLO` label flashes every 500 ms inside the bottom-right composer corner. Launch with `--yolo` to start enabled; the choice is never persisted or implicitly restored on resume. This does not enable tools. See the [YOLO warning and retained boundaries](../../README.md#yolo-mode-dangerous) before use.
- `F1`: show the non-selectable key-help list; arrows or PageUp/PageDown scroll it, and `Esc` closes it.
- `F3`: open the fuzzy command palette on a focused ordinary composer containing only an empty draft or a partial slash command. Type to search command names and descriptions, navigate with arrows/PageUp/PageDown/Home/End, and press `Enter` to insert the canonical name. `Esc` or `F3` closes without changing the draft. The palette shows usage and description; `F6` copies those details.
- `F7`: switch MAIN composer/output focus; child viewing keeps output focus.
- `Ctrl+Left/Right`: select previous/next agent from output only; composer word navigation is preserved.
- `F2`: show the selected agent’s complete status and label.
- Child views preserve MAIN’s draft and block every editing, paste, submit, steering, and command-discovery path.
- `F8`: show validated links retained in the transcript; Enter copies the selected address.
- In the output pane, click a semantic-check header to expand or collapse its bracketed details. `Ctrl+Up`/`Ctrl+Down` selects a semantic header (underlined); `Enter` or `Space` toggles it. Use `F2` to focus output first. Shift-click retains text-selection behavior.
- Fenced answer blocks: click `[Copy]` in the top border, or use `F7` to focus output, `Ctrl+Up/Down` to select the block control, then `Enter` or `Space`. The action sends the exact admitted body through the terminal clipboard transport. It excludes fences, labels, borders, and display wrapping. It is absent for unsupported terminals, empty/incomplete blocks, unavailable retained content, and compact layouts. `Sent to terminal clipboard` confirms dispatch, not acceptance by the terminal or local OS clipboard. Body selection and Ctrl+C/F6 retain their normal behavior.
- Finished child tabs display `[stopped]` and a small `x`. Click `x` to close that view. Closing the selected child returns to MAIN and preserves its draft; MAIN and active children have no close control.
- `F12`: hand mouse selection to the terminal; press it again to restore application mouse control.
- Double-click MAIN's `Context` meter: open `/context map` with mouse capture enabled, without consuming the draft or steering. In the flat map, arrows/PageUp/PageDown/Home/End and the wheel navigate, Tab switches ordered sources/category ranking, and Esc closes. The right summary retains aggregate category totals.
- Arrow keys scroll the focused transcript. `Shift` plus arrow keys selects text.

A leading partial slash token shows up to six autocomplete rows in catalog order. While visible, unmodified arrows/PageUp/PageDown/Home/End select a suggestion, `Tab` or `Enter` inserts it, and `Esc` dismisses only the suggestions. Completion never executes or submits a command, adds a space, or changes submission history; undo restores the previous draft in one step. Add any arguments and press Enter separately to submit. Ctrl+Enter still inserts a newline; hidden suggestions leave normal Tab indentation and editor navigation unchanged.

Discovery is absent for exact command names, arguments, prose, multiline input, selected text, secondary/steering prompts, other modals, transcript focus, and terminals below 40 x 12. Argument completion is not supported. Palette queries are limited to 256 characters and single-line paste; command discovery performs no host queries.

Selectors are centered, padded below their headings, and block background mouse input. `/tools`, `/hooks`/`/hooks list`, `/mcp`/`/mcp list`, `/extensions`, and MCP tool availability use keyboard-only checkbox trees: arrows navigate, Space applies now, typing/paste filters, F2 shows details, F6 copies selected detail text, and Esc/Enter closes while keeping acknowledged changes. Group changes affect only currently visible eligible members; essential and consent restrictions remain enforced by the host.

## Shared interactive commands

- `/agents [<delegationId> [cancel|cancel-child <assignmentId>]]`: list, inspect, or cancel delegations by GUID; tabs provide live child views. Bare `/agents` remains the live-run index.
- `/agents manage`: open the agent-package dialog. Arrows navigate, type to filter, F2 shows details, F3 → Verify verifies, and Space toggles a package or eligible filtered group. Mixed groups disable when any eligible member is enabled, otherwise enable. Partial outcomes are reported. Esc cancels verification or stops a toggle batch after the current package; completed changes remain. Reopen after a package changes.
- `/agents {verify|enable|disable} <agentId>`: apply the same package actions by exact case-sensitive ID. Verification alone does not enable a new custom package; a changed digest requires fresh approval. Command-word IDs stay in the argument slot, for example `/agents enable manage`. See [agent authoring](../agent-authoring.md).
- `/skills`: open the separate skill-package dialog, not the agent catalog. See [skill operations](skills.md).
- `/hooks [list|inspect|enable|disable|test|approve|revoke|audit]`: open the hook checkbox modal or manage a handler.
- `/extensions`: open the loaded-extension checkbox modal; Space loads/unloads and leaves the modal open.
- `/tools`: open the tool-availability checkbox modal; host-locked entries cannot be toggled.

- `/help`: display available interactive commands. In TUIKit, opens a scrollable modal with wrapped command and description columns; Up/Down, PgUp/PgDn, Home, and End scroll, and Esc closes it. Help text is not appended to the output pane.
- `/mcp [list|inspect|connect|disconnect|reconnect|capabilities|capability|enable|disable|resource|prompt|auth|logout|revoke|switch-account|diagnose]`: inspect or manage configured MCP profiles through the shared host authority. With no action, open the connection checkbox modal in TUIKit. Direct subcommands with missing IDs open selection dialogs; identity mutations require an exact confirmation. See [MCP connections](mcp-connections.md).
- `/open [path]`: open or switch repositories, choose trust, and select a solution when multiple candidates exist.
- `/quit`: exit cleanly.
- `/reasoning [none|minimal|low|medium|high]`: set reasoning effort when the active model supports the requested level.
- `/semantic_refresh`: force and await one complete semantic refresh without creating a model run. Requires a bound repository and solution.
- `/validation_recover`: ask for confirmation before accepting current diagnostics as a new baseline for future edits. No is the default. This does not validate earlier edits or establish build or test results. See [Validation baseline recovery](semantic-refresh.md#validation-baseline-recovery).
- `/theme`: choose one built-in or configured theme with the filtered Up/Down/Enter modal; Esc cancels.
- `/theme <id>`: switch directly and save the user-level default; `/theme current` reports the effective theme.
- `/thinking [on|off]`: enable, disable, or toggle live streaming of future sanitized reasoning using the `Reasoning` semantic style, equivalent to `Ctrl+T` on an empty composer when no argument is supplied. Previously displayed reasoning remains in the retained transcript.
- `/trust [inspect|read|build|mutation|automation]`: show the trust selector or set/upgrade the active repository trust directly. Persisted higher trust is not downgraded.

Repository trust and multi-solution choices use selection dialogs; themes use a filtered single-selection modal. Exact mutation review remains fail-closed; there is no plan-approval dialog in ordinary conversation. Invalid choices do not authorize an action. State-changing choices submit application commands; the terminal adapter does not call execution services directly.

The prompt is `Threadsmith >`; its fixed footer identifies the repository. Agent tabs have a one-cell gap using `AgentTabHeaderRole`. Names are bounded for terminal stability. TUIKit keeps activity and session status in fixed rows. During a turn, MAIN shows `ENTER to steer; ESC-ESC to cancel` after its activity timer; this transient hint disappears at completion or pause.

In the MCP connection checkbox modal, F3 opens actions for the selected OAuth-enabled profile. **Sign in / Authenticate** starts the existing browser flow; Esc cancels an active sign-in attempt and returns to the list. Space still controls connection checkboxes and group toggles. F2 shows details.

Resource and retention numbers above are defaults. Configure the applicable `tui:limits` and `execution` settings as described in [Resource limits](resource-limits.md). Screen geometry and key bindings remain unchanged.
