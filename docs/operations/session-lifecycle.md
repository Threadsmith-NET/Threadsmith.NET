# Session lifecycle, resume, and clone

Threadsmith stores repository-bound session metadata in the configured SQLite database. The interactive commands and headless APIs use one host transition boundary.

## Commands

- `/new` checkpoints the current session and activates an empty independent session. Repository trust, solution, configuration, tools, and mutation policy remain effective.
- `/resume <session-id>` restores an exact session for the open repository.
- `/resume` opens a newest-first numbered repository session selector. The current session is marked; selecting a writable current session is idempotent, while read-only history is re-evaluated.
- `/clone` checkpoints the current session and atomically copies its sanitized reconstructible conversation and governed evidence into a new top-level session. The confirmation prints `/resume <source-session-id>` on a copyable line.

Transitions require a complete safe boundary. Finish or cancel active model, tool, mutation, validation, skill, hook, or delegated work before retrying.

## Relaunching after exit

Use `threadsmith --tui --repository <path> --resume <session-id>` to resume at startup through the same lifecycle and history renderer as `/resume`. The ID must be a nonempty GUID; startup resume cannot be combined with a conversational request, MCP action, or standalone authentication action. An unavailable or repository-mismatched ID reports a startup error rather than silently creating another session. Repository trust and solution readiness still follow normal startup; historical permissions are not granted by resumption.

After `/quit` or a graceful Ctrl+C exit, Threadsmith restores the terminal and prints a copyable command for the session active at exit, including after `/new`, `/resume`, `/clone`, or `/open`. The command uses the current executable (or `dotnet` plus the application DLL), repository, selected solution when available, and exact session ID. It also carries absolute `--resume-database` and `--resume-artifacts` paths: these process-owned stores can remain in the original repository after `/open`, and archived message bodies can depend on that artifact directory. These resume-only options pin `persistence:path` and `persistence:artifactDirectory` after ordinary configuration loading, so even relative environment settings cannot redirect the resumed stores. Both require `--tui --resume` and absolute paths. All other configuration precedence is unchanged; trust flags, secrets, raw-model-log paths, and arbitrary original command-line overrides are not copied.

Windows commands are quoted for **PowerShell** and include its `&` invocation operator; macOS/Linux commands use POSIX-shell quoting. Run them on the same machine while the executable and persisted history remain available. No resume command is printed before a durable session is activated, for headless commands, or when paths contain terminal control characters. A forced kill or closed terminal cannot reliably print shutdown output.

## Restoration and compatibility

Resume combines tolerant event replay with the conversation archive and persisted session model/reasoning snapshot. Unknown legacy state is reported and is not fabricated. If an exact persisted reasoning level is no longer supported it resets visibly to `none`; a missing or incompatible model reports `/models` guidance rather than silently assigning repository defaults.

Compatibility follows the event reader's per-event schema support, including supported schema-2 repository, approval, plan and mutation events. A prior read-only catalog mark is re-evaluated on resume; it does not permanently prevent recovery after the host gains support for that history. Truly unsupported or unreadable events remain inspectable only, with an explicit read-only status and rejection of new turns rather than a misleading missing-session error. Replaying history does not repeat tools, grant approvals or apply staged changes.

Workspace identity, effective trust, selected solution and compiler readiness come from the currently opened repository through the same binding path used by new and cloned sessions. Persisted workspace IDs are historical data. Without a current binding, they are cleared and repository tools require an explicit repository open.

Interactive resume replaces the entire retained output with a bounded recent window of saved user messages and assistant replies in chronological order, positioned at the latest exchange. This also applies when selecting the current session. User messages use the ordinary input style and assistant replies follow the current Markdown setting. Earlier output from the session being left is discarded, including selection and scroll position; Home cannot recover it. Empty archives still clear the output, unavailable saved bodies receive a placeholder, and omitted history is reported. Failed transitions leave the existing output intact.

Context inspections and process-local provider continuation/cache handles are invalidated. The next request is assembled through the canonical stateless path. Hidden reasoning, raw provider transcripts, credentials, OAuth state, transient activity, and original terminal scrollback are neither restored nor cloned; the resumed output is rebuilt from the sanitized visible-message archive.

## Durable goals

Goal set, replacement, cancellation, and completion are saved immediately with revision-checked writes independent of ordinary lifecycle checkpoints. Goal text is sanitized before persistence, just like conversation history. Migration 24 adds goal text and a monotonic revision; older sessions start without a goal. Interrupting a run, a provider failure, or reaching a limit does not complete the goal. Ambiguous replies and questions requiring user input pause the turn while keeping the goal open.

Interactive `/resume` and startup `--resume` restore the goal before presenting the session. After startup and history restoration, a writable session with a pending goal automatically submits one `continue` request through ordinary admission, execution, approval, cancellation, and presentation paths. A failed or cancelled continuation returns to the composer rather than automatically retrying. Read-only history never auto-submits. No old tool operation or approval is replayed; the model resumes the objective from restored history and current state. Completed/cancelled goals do not restart, and `/clone` does not inherit the source goal.

## Repository scoping and privacy

The selector lists only sessions whose host-derived canonical repository identity matches the currently opened repository. An exact ID from another repository reports the repository display name but never changes working directory, trust, or solution. Picker previews are sanitized and bounded.

A clone receives new message, run, and session identities. It does not duplicate active execution checkpoints, approvals, mutation transactions, worker leases, hook invocations, cancellation sources, or opaque provider continuation handles. Source and clone diverge independently.

## Troubleshooting

- **Session not found:** verify the complete GUID and the configured persistence database.
- **Belongs to another repository:** open that repository explicitly, then resume.
- **Inspectable only:** legacy/future state could not be reconstructed safely; retain the database for diagnostics.
- **Safe-boundary rejection:** cancel or await current work and retry.
- **Model unavailable:** use `/models`, then `/reasoning` if needed.

Migration 8 is additive and transactional. A migration failure leaves the prior schema version readable.

Explicit repository memories are shared by sessions in the same canonical repository and survive `/new`, resume, clone, and restart. They do not copy as session-owned facts or cross repository boundaries. [Automatic turn summaries](conversation-context.md#automatic-memory) also belong to the repository, not the session. Starting a new session does not clear them or restart their retention window. Recall uses the original completion time, not the resume or clone date. Restoring a session does not revive legacy conversation snapshots. Stateless omits prior memory.
