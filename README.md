# Threadsmith.NET

A .NET-native, terminal-first coding harness that treats C# code as code, not just text.

Threadsmith.NET opens real .NET repositories with Roslyn and MSBuild and runs an ordinary model conversation with governed tools backed by compiler semantics. The model reads source, chooses related edits, and calls `edit_source`; the host authorizes exact diffs, applies changes transactionally, and returns advisory compiler feedback.  Interactive use defaults to a full-screen TUIKit interface; the same application workflows are available headlessly for scripts and CI.

Threadsmith.NET is currently in beta and under active testing and refinement. See the [user guide](docs/user-guide.md) for current product behavior.

## Why Threadsmith?

Many coding agents treat a repository primarily as text and depend on repeated edit/build/test cycles to discover whether a change was valid. Threadsmith combines model reasoning with host-owned discovery, governed mutation, and targeted validation. When a repository is trusted for build execution, compiler-backed evidence improves navigation, impact analysis, refactoring, and early detection of syntax or binding problems. A text-only path remains available when semantic evaluation is unavailable, unnecessary, or inappropriate.

Threadsmith is designed for unfamiliar or large C# solutions, multi-project changes, refactoring, API evolution, and work where dependencies or overloads make text-only editing unreliable. Its core principles are:

- **Compiler-aware evidence** — Roslyn and MSBuild provide symbol, reference, caller, project, and diagnostic context.
- **Code exploration tools** — The `code_explore` tool accepts natural-language questions about the repository. Compiler-backed symbol, reference, call, implementation, and syntax tools provide more focused evidence. Use source and Git inspection for current behavior and repository history.
- **Human-governed changes** — mutation policy controls exact-diff review or auto-authorization. Micro-manage or "Looks good to me!" and everything in between - your choice. 
- **Transactional mutation** — proposed changes are confined to permitted paths, staged, shown as exact diffs, authorized under host policy, and applied transactionally with source preconditions and committed-byte verification.
- **Asynchronous compiler and analyzer feedback** — Roslyn, MSBuild, and. NET analyzers are integrated into the loop, providing as much or as little feedback to the model as you want, as early as possible. Many issues are detected and corrected before the first build. Uses analyzer and .editorconfig setting directly from your project, so the model receives the same feedback you receive in the IDE. Amazing! 
- **Interactive/headless parity** — the terminal and automation adapters project the same application commands and state.
- **Replaceable integrations** — model providers, extensions, MCP, hooks, embeddings generation, Roslyn, and terminal libraries remain behind host-owned contracts. Interface with remote or local models. Full-featuted Codex, Anthropic, Open Router, and generic OpenAI-compatible providers already integrated, including full Codex auth flow. Ollama, vLLM, sglang, llama.cpp all supported. 
- **Advanced Context Management** — context is aggressively managed to avoid unnecessary growth, allowing for long work sessions without ever having to compact the context window. Prior-turn tool result receipts and cross-turn, session-scoped recall ability of tool results keep old information out of the context but make it available on request to the model if needed. Enjoy a visual context viewer to easy see what's taking up space, in detail. 
- **Private** — Use any model provider you want or run completely local. No external logging or telemetry, ever.
- **Native Skills** — Next-level skills! Create native Threadsmith skills that run in a clean context with host-enforced input and output schemas, as well as access to skill-specific tools, packaged C# scripts, and more!
- **Advanced C# Scripting Host Tool** Models can leverage high-performance pools of scripting hosts that provide bounded, in memory sub-second scripting capabilities. Scripts are saved in the scratchpad for the session duration and can reused by the model. Or shipped in your repo. Or packaged with a native skill. Even better - scripts have access to whatever tools you want to enable for them, allowing for powerful scripts that can chain multiple tool invocations in code, on the fly - avoiding unnecessary round trips and token burn. This is very similar to "code mode" in other harnesses. True next-level capability!
- **Advanced Command Policy System** authorize explicitly in as much or as little detail as you want, which commands you want to be available via the run_process tool. Threadsmith even includes a native skill that will help you create the validated policy JSON to put into your user configuration. Everything from "allow nothing" to "YOLO" and everything in between. It's your workstation and it's completely up to you.
- **It's Good to Have Goals** The /goal command to set a goal for a turn and the host will check that the goal is achieved - and if not, instruct the model to continue working until the goal is reached or definitively cannot be met. Very helpful for pesky models that just stop working for no discernible reason, despite specific instructions to the contrary.
- **Memories** — Keep standing preferences and situational notes with the `memories` tool. Optional reconciliation helps prevent conflicting additions. Local embeddings, lexical search, concepts, and optional reranking support recall. Open `/memory` to manage notes.
- **[Automatic memory](docs/user-guide.md#automatic-memory)** — Opt in to a separate background model request that can save a durable decision, correction, or finding after a successful turn. This can add model cost. Set `tools.config.memories.AutomaticMemory.Enabled` to `true` in `~/.threadsmith/config.json`, restart, and run `/memory automatic` to verify. In `/memory`, press **Tab** to reach **Automatic memories**. Relevant summaries return newest first across local sessions in the same repository (14 days by default). Repository Intelligence and Archeology have been removed; automatic memory learns from turns, not repository scans or Git history.

Threadsmith is a governed execution environment, not a general operating-system sandbox. Grant repository trust deliberately and use the minimum level required for the task. The [user guide explains each trust level](docs/user-guide.md#trust-levels), and the [safety model](docs/user-guide.md#safety-model) describes the enforced boundaries and limitations. Leverage the command policy editor and other in-depth configuration options to allow or deny specific shell commands and other tool access. The best cross-platform way to run Threadsmith in isolation is through a container. I'm not going to try to come up with sandbox strategies for all three platforms when containers are easy and work fine. (Instructions coming soon!)

## Policy-based Shell Control

If you spend the time to properly configure the command policies, you can really lock the system down and only allow the specific behaviors that you need. In my opinion, in most cases a sandbox isn't needed. I've personally tested this with an abliterated model with instructions to pretend that it was on an episode of "Agents Gone Wild" and the model wasn't able to "escape". 

## YOLO mode (dangerous)

Launch with `--yolo`, or press **Ctrl+Alt+Y** in the TUIKit frontend while idle, to toggle a session-only permission bypass. Changes are rejected during a turn, including admission and cleanup; they are never deferred. A flashing **YOLO** label appears inside the lower-right composer border, alternating every 500 ms.

YOLO bypasses filesystem permission checks for `read_file`, `list_files`, `search`, `write_file`, and `edit_source`; `run_process` command policies, approval, and executable allowlists; and web-search/fetch consent and domain restrictions, including non-GET approval. Web requests may reach private HTTP(S) addresses and arbitrary ports, and non-GET requests may follow redirects. **Enabled tools can read or overwrite sensitive files, execute arbitrary commands, and send data or destructive requests without a permission prompt.** Use only in an environment whose data and credentials you are prepared to expose.

YOLO removes the parent's normal filesystem permission ceiling when creating assignments, but each child remains bounded by its frozen assignment scope and tool capabilities. Child file mutations reject symbolic links and junctions that could escape those roots; parent YOLO operations retain their link-access bypass. Root searches intentionally include normally ignored/generated directories, so searches can do substantially more work.

YOLO does **not** enable tools, expand an existing child's assignment, or bypass cancellation, input/output limits, overwrite opt-in, source preconditions, transactional integrity, or compiler admission. While YOLO is active, `edit_source` also accepts absolute paths and parent-relative paths outside the repository through the same transactional writer, including stale-read checks and exact rollback. External endpoints are outside the active repository's compiler-analysis scope. Normal mode continues to require confined repository-relative endpoints. The setting lives only in the running host session: it survives `/new` but is not saved in configuration or restored on restart/resume unless `--yolo` is explicitly supplied again. Turning it off restores the existing restrictions without saving new grants.

## Who is Threadsmith for?

Short answer: me—and, I hope, other developers who value .NET, strong typing, and compiler-aware agentic engineering. The project grew from the belief that better structure and better evidence can help agents produce cleaner code with fewer avoidable runtime and integration errors. The approach is especially relevant to substantial C# codebases, but its underlying ideas can apply to other languages and toolchains too.

## Requirements

- .NET 11 SDK selected by [`global.json`](https://github.com/Threadsmith-NET/Threadsmith.NET/blob/main/global.json) (11.0.100 or a later 11.0.1xx patch) when building from source.
- PowerShell for the examples below. Bash and Git Bash should also work, although every combination has not been tested.

Self-contained release artifacts include the matching .NET runtime. See [release installation and verification](docs/operations/release-packaging.md) for supported packages and platform-specific instructions.

## Quick start

Restore and build the repository:

```powershell
dotnet restore src\Threadsmith.sln
dotnet build src\Threadsmith.sln
```

From the repository you want to inspect, launch the interactive terminal:

```powershell
dotnet run --project C:\source\repos\Threadsmith\src\Threadsmith.App -- --tui
```

When running Threadsmith against its own source tree, use:

```powershell
dotnet run --project src\Threadsmith.App -- --tui
```

For a headless request:

```powershell
dotnet run --project src\Threadsmith.App -- "inspect this repository"
```

The current directory is the default repository. Interactive startup guides trust and ambiguous solution selection. For repository and solution arguments, compiled-application usage, terminal commands, and configuration, continue with the [user guide](docs/user-guide.md#starting-threadsmith).

## Releases
Packaged releases are available on the [releases](https://github.com/Threadsmith-NET/Threadsmith.NET/releases) page. Note that the latest release is not necessarily the latest commit on the main branch. The main branch is under active development and may be unstable.

## Docs First-Reads

- [Tools and tool availability](docs/user-guide.md#tools-and-tool-availability)
- [How repository changes are governed](docs/user-guide.md#how-repository-changes-are-governed)
- [Governed skills and reusable workflows](docs/user-guide.md#governed-skills-and-reusable-workflows)
- [Parallel agents and package management](docs/operations/parallel-agents.md) — select shipped or custom agents, manage approval with `/agents manage`, and inspect or cancel live runs with `/agents`.
- [Model providers, secrets, and reasoning](docs/user-guide.md#model-providers-secrets-and-reasoning)
- [MCP connection profiles](docs/user-guide.md#mcp-connection-profiles)

## Project layout

```text
Threadsmith/
├── src/
│   ├── Threadsmith.sln                    # product solution
│   ├── Threadsmith.App/                  # composition root and executable host
│   ├── Threadsmith.Core/                 # commands, events, projections, and core contracts
│   ├── Threadsmith.Policies/              # command-policy contracts and shipped defaults
│   ├── Threadsmith.Execution/            # governed turn and run orchestration
│   ├── Extensions/                       # packaged extension implementations (Neo4j)
│   ├── Threadsmith.Context/              # evidence, conversation context, prompts, and model resolution
│   ├── Threadsmith.Models/               # provider-neutral model contracts
│   ├── Threadsmith.Models.OpenAiCompatible/ # generic OpenAI-compatible provider adapter
│   ├── Threadsmith.Models.OpenAiCodex/    # native Codex provider adapter
│   ├── Threadsmith.Models.Anthropic/      # Anthropic provider adapter
│   ├── Threadsmith.Tools/                # tool registry, policy, and built-ins
│   ├── Threadsmith.DotNet/               # Roslyn/MSBuild discovery and semantic operations
│   ├── Threadsmith.Workspaces/            # repository lifecycle and transactional mutation
│   ├── Threadsmith.Validation/            # build, diagnostic, and test validation
│   ├── Threadsmith.Skills/                # native skills support and shipped, maintained skills
│   ├── Threadsmith.Persistence/           # durable events, artifacts, and migrations
│   ├── Threadsmith.Interaction/           # frontend-neutral interactive coordination
│   ├── Threadsmith.Tui.TuiKit/            # default terminal frontend
│   ├── Threadsmith.Extensions.Abstractions/ # stable extension contracts
│   ├── Threadsmith.Extensions.Runtime/    # extension host runtime and loading
│   ├── Threadsmith.Cli/                   # headless shell
│   ├── Threadsmith.Mcp/                   # MCP connectivity and imported tools
│   ├── Threadsmith.Hooks/                 # lifecycle hooks
│   ├── Threadsmith.Telemetry/             # host telemetry
│   ├── Threadsmith.Embeddings.Local/      # local embeddings adapter
│   ├── Threadsmith.Reranking.Local/       # local reranking adapter
│   └── Threadsmith.Scripting.Worker/         # isolated C# scripting host worker
├── tests/                                 # architecture and behavior verification
├── docs/                                  # user, operations, authoring, and architecture documentation
├── eng/                                   # release, packaging, and CI validation scripts
└── .threadsmith/config.example             # annotated repository configuration schema
```

## Contributing

Bug reports, feature proposals, code changes, and documentation improvements are welcome. Please read [CONTRIBUTING.md](CONTRIBUTING.md) for setup, coding standards, testing expectations, the policy for AI-assisted contributions, and the pull-request checklist. Participation is governed by the [Code of Conduct](CODE_OF_CONDUCT.md).

Areas where additional testing is especially useful include provider authentication, MCP and SSO flows, cross-platform terminal behavior, and installer verification—particularly on macOS.

## Documentation

- **[User guide](docs/user-guide.md)** — installation, repository onboarding, trust, commands, governed changes, tools, models, configuration, automation, safety, and troubleshooting.
- [Documentation index](docs/index.md) — operations, authoring, architecture, testing, and guardrail references.
- [Operations references](docs/operations/README.md) — focused subsystem configuration and workflows.
- [Contributing guide](CONTRIBUTING.md) — development setup, repository standards, tests, commits, and pull requests.
- [Architecture decisions](docs/architecture/README.md) — accepted decisions and subsystem contracts.

## License

Threadsmith.NET is licensed under the [Apache License 2.0](LICENSE) and is provided on an “AS IS” basis, without warranties or conditions of any kind.
