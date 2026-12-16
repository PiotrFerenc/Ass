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

Configuration is the standard .NET `appsettings.json`, section `Ass`, read through `Microsoft.Extensions.Configuration`.
Sources, lowest to highest priority:

| # | Source | Location |
|---|---|---|
| 1 | `appsettings.json` **next to the program** (`AppContext.BaseDirectory`; read-only for Ass; a sample ships with the build) | e.g. `~/.dotnet/tools/.store/ass.cli/<ver>/.../tools/net10.0/any/appsettings.json` (the first-run message prints the real path) |
| 2 | User override file `appsettings.user.json` (writable) | Linux `~/.config/ass/` (or `$XDG_CONFIG_HOME/ass/`), macOS `~/Library/Application Support/ass/`, Windows `%APPDATA%\ass\` |
| 3 | Environment variables | prefix `ASS_`, `__` is the section separator: `ASS_Ass__Model`, `ASS_Ass__Endpoint`, `ASS_Ass__ApiKey`, `ASS_Ass__Headers__X-Tenant`, `ASS_Ass__MaxOutputTokens`, ... (arrays: `ASS_Ass__AllowedCommands__0`) |
| 3b | API key shortcuts (override everything above) | `OPENAI_API_KEY` or `ASS_API_KEY` |

A missing file is fine (defaults + first-run guidance); a corrupt file is ignored with a logged warning. The project-level
`.ass/settings.json` is **no longer a configuration source**: allow/deny lists are global. Arrays follow standard .NET merging
(by index), so to replace a list from a lower source supply at least as many entries.

Keys (`Ass:` section): `Model` (required), `Endpoint` (base URL of the OpenAI-compatible API, default `https://api.openai.com/v1`), `Headers` (extra HTTP headers), `ApiKey` (optional), `Provider` (optional, only `openai`), `MaxContextWindowTokens`,
`MaxOutputTokens`, `MaximumIterationsPerRequest`, `AllowedCommands` / `DeniedCommands` (shell allow/deny lists), `ShellTimeout`
(`hh:mm:ss`), `ShellMaxOutputBytes`.

Runtime writes never touch the program directory (it is often read-only, e.g. a dotnet tool). They go to `appsettings.user.json`
(atomic write, other keys preserved, mode 0600 on Unix): the `/model` choice, the remembered "do not offer `git init`" decision
(`Ass:GitInitDeclinedRoots`, canonical root paths, per directory) and the skill trust store `Ass:TrustedSkillSets`.
`TrustedSkillSets` is honoured **only** in the user override file (ignored with a warning in `appsettings.json`).
An API key in `appsettings.json` is allowed (it is not in any repository) and is never logged; Ass never writes a key there.

Ass talks to one LLM through an **OpenAI-compatible endpoint** (Chat Completions); other providers are not supported.
`Endpoint` must be an absolute http(s) URL (plain `http` works but logs a warning). `ApiKey` is optional: credentials may come
only from `Headers`. Every header in `Headers` is sent with every request and replaces a header of the same name, so a configured
`Authorization` header overrides the default `Bearer <ApiKey>`. Header names must be valid HTTP tokens, values must not contain
control characters (CR/LF), `Host`/`Content-Length`/`Transfer-Encoding`/`Connection`/`Content-Type` are reserved, at most 32 headers
and 4096 characters per value. Header values are treated as secrets (redacted from logs, never printed in errors).
`Headers` is read from `appsettings.json`, `appsettings.user.json` and environment variables only.

Examples (`appsettings.json` or `appsettings.user.json`):

```json
{ "Ass": { "Model": "<model id>", "ApiKey": "<your key>" } }
```
Public OpenAI (default endpoint). Company gateway with a tenant header and a gateway token instead of an API key:

```json
{ "Ass": { "Model": "<model id>", "Endpoint": "https://llm.internal.example/v1",
           "Headers": { "X-Tenant": "my-team", "Authorization": "Bearer <gateway token>" } } }
```
The same through environment variables (the secret stays out of files; header names with dashes work as variable names on
Linux/macOS/Windows, but not in some shells, so set them with `env` or from your process manager):

```sh
env 'ASS_Ass__Endpoint=https://llm.internal.example/v1' 'ASS_Ass__Headers__Authorization=Bearer <gateway token>' ass
```

On first run without a valid configuration Ass prints the resolved paths and the variable names, then exits with code 2.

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
