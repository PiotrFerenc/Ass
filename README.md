# Ass

Ass is an interactive C#/.NET coding agent for the terminal, in the spirit of Claude Code. It works on a local solution
(`.sln`, `.slnx`, `.csproj`), understands code through Roslyn, edits files with per-call approval, and can undo its changes
through git checkpoints. The LLM is pluggable (`Microsoft.Extensions.AI` `IChatClient`); the agent core is the Microsoft Agent
Framework harness.

## Build and run

Requires the .NET 10 SDK.

```
dotnet build Ass.slnx
dotnet test Ass.slnx
dotnet run --project src/Ass.Cli -- [path]      # path = solution directory, default: current directory
```

The assembly/tool name is `ass` and the project is `PackAsTool`-ready (`dotnet pack src/Ass.Cli`), but no package is published.
There are no command-line flags in the MVP, only the optional positional path.

## Configuration

Settings are JSON files at two levels; the project file overrides the user file.

| Level | Location |
|---|---|
| User | Linux `~/.config/ass/settings.json` (or `$XDG_CONFIG_HOME/ass`), macOS `~/Library/Application Support/ass/settings.json`, Windows `%APPDATA%\ass\settings.json` |
| Project | `<solution dir>/.ass/settings.json` |

Keys: `provider` (`anthropic`, `openai`, `ollama`), `model`, `apiKey` (user level only), `endpoint`, `maxContextWindowTokens`,
`maxOutputTokens`, `maximumIterationsPerRequest`, `allowedCommands` / `deniedCommands` (shell allow/deny lists),
`shellTimeout`, `shellMaxOutputBytes`, `offerGitInit`.

```json
{ "provider": "anthropic", "model": "<model id>", "apiKey": "<your key>" }
```

The API key can also come from the environment: `ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, `AZURE_OPENAI_API_KEY` or `ASS_API_KEY`.
Keys in the project file are ignored. On first run without a valid configuration Ass prints these instructions and exits with
code 2.

Other locations: logs `<user data dir>/logs` (Linux `~/.local/share/ass`), input history `<user data dir>/history.txt`, sessions
and file memory under `<solution dir>/.ass/`, skills in `~/.ass/skills` (user) and `<solution dir>/.ass/skills` (project, asks
for trust once per content hash).

Telemetry: OpenTelemetry traces for the `Ass.Agent` source; export only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set.

## Slash commands

`/help`, `/exit`, `/clear` (fresh conversation), `/todos`, `/mode [plan|execute]`, `/resume [id]`, `/model [name]`,
`/compact`, `/undo`. End a line with `\` for multi-line input. Ctrl+C cancels the running turn; pressing it twice within two
seconds exits.

## Security model

- All file and shell access is confined to the solution directory (paths canonicalised, symlinks and `..` resolved).
- Writing tools (edit, write, git commit/branch, refactoring apply, shell commands outside the allow list) need approval for
  every call, with a coloured diff. "Always allow" adds a session-only rule: by tool name for file/refactoring tools, by exact
  arguments for shell and git. Denied shell commands are rejected without asking. Shell runs have a timeout and an output cap.
- Git is the safety net: before a turn that writes, a checkpoint is created on a hidden ref and `/undo` restores it. If the
  directory is not a repository Ass asks whether to create one (declining is remembered in the project settings and `/undo`
  is then unavailable). Files that look like secrets are left out of the initial commit and listed; `/undo` does not cover them.
- API keys are only read from the user settings file or environment, never written to the project, and are scrubbed from logs.
- Project skills are untrusted input: they are loaded only after you confirm, and a content change revokes the trust.

## Architecture

Clean Architecture; dependencies point inwards and every agent tool is a thin adapter over a Mediator request.

| Project | Role |
|---|---|
| `Ass.Domain` | `Result`/`Error` and domain primitives |
| `Ass.Application` | Mediator commands/queries and handlers, ports (`IFileSystem`, `IGitService`, ...), pipeline behaviors (logging, validation, command policy, checkpoints) |
| `Ass.Agent` | MAF harness factory, agent runner (events, approval loop, session persistence), chat-client providers, agent tools, skills |
| `Ass.Infrastructure.Roslyn` | Workspace service (per-turn workspace, prefetch, invalidation), code navigation, diagnostics |
| `Ass.Infrastructure.Refactoring` | Preview/apply refactorings and syntax edits |
| `Ass.Infrastructure.Environment` | Workspace root, file system, command policy, shell runner |
| `Ass.Infrastructure.Git` | Git service and checkpoints |
| `Ass.Infrastructure.Persistence` | Settings, session store, project memory, skill trust store |
| `Ass.Cli` | Composition root (`ass`): Generic Host, Serilog, OpenTelemetry, Spectre.Console TUI, adapters between the TUI and the agent |

Roslyn workspace freshness (AR-3f): after a tool call that may change files behind Roslyn's back (`run_shell` commands not on a
short read-only list, git branch switches) the workspace is invalidated and reloaded on next use. `dotnet build/test` do not
invalidate it.
