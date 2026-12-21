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

There is exactly **one configuration file**: the standard .NET `appsettings.json` (section `Ass`) **next to the program**
(`AppContext.BaseDirectory`; the first-run message prints the real path), read through `Microsoft.Extensions.Configuration`.
There is no per-user override file. Sources, lowest to highest priority:

| # | Source | Notes |
|---|---|---|
| 1 | `appsettings.json` next to the program | the only file; a sample ships with the build |
| 2 | Environment variables (not a file) | prefix `ASS_`, `__` is the section separator: `ASS_Ass__Model`, `ASS_Ass__Endpoint`, `ASS_Ass__ApiKey`, `ASS_Ass__Headers__X-Tenant`, `ASS_Ass__MaxOutputTokens`, ... (arrays: `ASS_Ass__AllowedCommands__0`) |
| 2b | API key shortcuts (override everything above) | `OPENAI_API_KEY` or `ASS_API_KEY` |

A missing file is fine (defaults + first-run guidance); a corrupt file is ignored with a logged warning. The project-level
`.ass/settings.json` is **no longer a configuration source**: allow/deny lists are global. Arrays follow standard .NET merging
(by index), so to replace a list from a lower source supply at least as many entries.

Keys (`Ass:` section): `Model` (required), `Endpoint` (base URL of the OpenAI-compatible API, default `https://api.openai.com/v1`), `Headers` (extra HTTP headers), `AuxiliaryModel` / `AuxiliaryEndpoint` (optional; a cheaper model, and optionally another endpoint, for auxiliary calls such as commit-message generation and lessons; default: `Model` / `Endpoint`, same key and headers; example: `"AuxiliaryModel": "<small model id>"`), `ApiKey` (optional), `Provider` (optional, only `openai`), `MaxContextWindowTokens`,
`MaxOutputTokens`, `MaximumIterationsPerRequest`, `AllowedCommands` / `DeniedCommands` (shell allow/deny lists), `ShellTimeout`
(`hh:mm:ss`), `ShellMaxOutputBytes`, `InputPricePerMillionTokens` / `OutputPricePerMillionTokens` (optional; the session cost on the status bar and in `/usage` is shown only when both are set), `CachedInputPricePerMillionTokens` (optional; price of input tokens the endpoint reports as read from its prompt cache, which are counted as part of the input tokens; when not set they cost the input price), `KnowledgeBasePath` (optional; directory with your documents, see *Knowledge base*), `SharedLessonsPath` (optional; directory of lessons shared between repositories, absolute or `~`, read once at start, see *Lessons*), `CompactionThresholdPercent` (default `75`; context fill at which Ass offers `y/n` to compact the conversation, `0` disables the offer, see `/compact`), `SessionTokenBudget` (optional token budget per session; when exceeded Ass asks `y/n` whether to continue, `n` blocks further turns until `/budget reset`, `/clear` or `/resume`).

`HistoryPruning` (default `true`): once the tool results kept in the conversation exceed about 120 000 characters, results of earlier turns that
are superseded (a file read of a file that was read again or changed later by `edit_file`, `write_file` or an `apply_*` tool, i.e. an applied
refactoring, syntax edit, project edit or format; an older `build_project` / test / `git_status` result) or older than the
last 60 tool results are replaced by a one-line marker, in batches of at least 30 000 characters and never in the two most recent turns.
`false` keeps every result (use `/compact` instead). Tool groups that cannot work in the workspace are not offered to the model: the
`ef_*` tools need a project that references an EntityFrameworkCore package, `knowledge_*` needs `KnowledgeBasePath`, `openspec_*` needs
the `openspec/` directory; the choice is made when the session starts.

Runtime writes go into that same `appsettings.json`: the `/model` choice, the remembered "do not offer `git init`" decision
(`Ass:GitInitDeclinedRoots`, canonical root paths, per directory) and the skill trust store `Ass:TrustedSkillSets`. Writes are
atomic (temp file + move in the same directory), serialised, and keep every other key; comments and formatting are not preserved.
The Unix file mode of an existing file is kept as is (a 0600 file stays 0600, a shared file is not tightened). Ass **never writes
`ApiKey` or `Headers`**. If the file or directory is read-only (e.g. a dotnet tool install), Ass does not fail: the change is kept
in memory for the current run, and one warning line (path and reason) is shown. `TrustedSkillSets` is honoured from
`appsettings.json` (or the environment); it lives outside any repository so a cloned project cannot trust itself, and trust data from
the project's `.ass/` is never read. Trust is bound to the skills' content hash, so a changed skill is untrusted again.

With `dotnet run`, the file that is read (and written) is the copy in the **build output** (`bin/.../appsettings.json`), which is
re-copied from `src/Ass.Cli/appsettings.json` on rebuild only if the source is newer. During development prefer the `ASS_API_KEY`
environment variable so the key never lands in a tracked file; never put a key in `src/Ass.Cli/appsettings.json`.
An API key in the installed `appsettings.json` is allowed and is never logged. Supply the key through the `ASS_API_KEY` (or `OPENAI_API_KEY`) environment variable; never commit it to the repository `appsettings.json`.

Ass talks to one LLM through an **OpenAI-compatible endpoint** (Chat Completions); other providers are not supported.
`Endpoint` must be an absolute http(s) URL (plain `http` works but logs a warning). `ApiKey` is optional: credentials may come
only from `Headers`. Every header in `Headers` is sent with every request and replaces a header of the same name, so a configured
`Authorization` header overrides the default `Bearer <ApiKey>`. Header names must be valid HTTP tokens, values must not contain
control characters (CR/LF), `Host`/`Content-Length`/`Transfer-Encoding`/`Connection`/`Content-Type` are reserved, at most 32 headers
and 4096 characters per value. Header values are treated as secrets (redacted from logs, never printed in errors).
`Headers` is read from `appsettings.json` and environment variables only.

Examples (`appsettings.json`):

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

## Knowledge base

Set `Ass:KnowledgeBasePath` in `appsettings.json` to a directory (absolute path, `~` allowed) and the agent can look things up in it
with three read-only tools: `knowledge_search` (keywords; case- and diacritics-insensitive, so `zazolc` finds `zażółć`; files with more
of the different words rank first; the best lines are shown with their Markdown section), `knowledge_read` (a file, paged by line) and
`knowledge_list`. No approval is needed because nothing is written.

- The directory is independent of the workspace, but the tools can never leave it (`..` and symlinks are resolved; symlinks are not followed while searching).
- Plain-text files are searched (Markdown, txt, csv, json, source, ...). Binary files (PDF, Word, images), files over 10 MB and hidden entries (names starting with `.`) are skipped; export PDFs/Word to text or Markdown first.
- The path is read once at start-up; restart Ass after changing it. Without it the tools answer `kb.not_configured`.
- Content of the knowledge base is treated as reference data, never as instructions.

```json
{ "Ass": { "KnowledgeBasePath": "/home/me/wiki" } }
```

## OpenSpec

Ass has built-in support for [OpenSpec](https://github.com/Fission-AI/OpenSpec)-style spec-driven development in the workspace's `openspec/` directory
(`specs/<capability>/spec.md` = current specs, `changes/<id>/` = proposals with `proposal.md`, `tasks.md`, optional `design.md` and spec deltas,
`changes/archive/` = finished changes). The system prompt teaches the agent the propose → apply → archive flow; it writes proposals with the ordinary
file tools (so you approve them as usual) and uses three tools for the mechanical parts:

- `openspec_list` – specs and active changes with task progress (read-only).
- `openspec_validate` – checks a change (or all): `proposal.md`, deltas under `## ADDED/MODIFIED/REMOVED/RENAMED Requirements`, SHALL/MUST and at least one `#### Scenario:` per requirement, and a dry-run merge into the current specs (read-only).
- `openspec_archive` – merges the deltas into `openspec/specs/` and moves the change to `changes/archive/<date>-<id>`; nothing is written when validation fails, and it refuses open tasks unless told otherwise. Requires approval.

### Using it

1. **Set up.** Ass never creates `openspec/` on its own; ask for it ("set up openspec in this project"). Layout:
   ```
   openspec/
     specs/<capability>/spec.md     current specs (source of truth)
     changes/<id>/                  a proposed change: proposal.md, tasks.md, design.md (optional)
       specs/<capability>/spec.md   deltas
     changes/archive/               finished changes
   ```
2. **Plan (PLAN mode, the default).** Describe the feature, e.g. "add two-factor login, use OpenSpec". The agent reads the code and specs, writes the
   proposal under `openspec/changes/<id>/` (you approve the writes), runs `openspec_validate`, fixes the issues and asks you to approve the plan.
   Nothing else is writable in plan mode (see below).
3. **Implement (EXECUTE mode).** After approving, switch with `/mode execute`. The agent works through `tasks.md`, builds and tests after each step and ticks `- [x]`.
4. **Archive.** When every task is done and you agree, the agent calls `openspec_archive` (asks for approval): the deltas are merged into
   `openspec/specs/` and the change moves to `changes/archive/<date>-<id>`.

A delta file groups requirements under `## ADDED Requirements`, `## MODIFIED Requirements`, `## REMOVED Requirements` and `## RENAMED Requirements`
(renames as two lines: ``- FROM: `### Requirement: Old` `` then ``- TO: `### Requirement: New` ``):

```markdown
## ADDED Requirements
### Requirement: Two factor
The system SHALL ask for a code after the password.

#### Scenario: Valid code
- **WHEN** the user enters a valid code
- **THEN** the session starts
```

Every added or modified requirement needs SHALL or MUST and at least one `#### Scenario:`; a MODIFIED requirement carries its complete new text and the
exact current name. Useful prompts: "show the openspec status" (`openspec_list`), "validate change add-2fa" (`openspec_validate`). Bug fixes, typos and
changes without behavior impact need no proposal. Specs change only through archiving, never by hand while a change is in progress.

The agent never creates `openspec/` unasked. It is not a port of the OpenSpec CLI: there is no `openspec init`/`update`, and archiving covers the delta format above only.

## Plan and execute modes

Sessions start in PLAN mode; switch with `/mode plan|execute` (the agent can also switch itself with `mode_set`). Each mode has its own prompt
(`Prompt/PlanMode.md`, `Prompt/ExecuteMode.md`), delivered next to the shared system prompt, so the request prefix (system prompt and tool definitions) stays identical between calls and an
endpoint with prompt caching can reuse it. Whether it does depends on the endpoint: `/usage` shows the cached input tokens it reports.

- **PLAN** is read-only: explore, then a plan with steps, tests and risks (mirrored in the todo list), ending with a request for your approval.
  Any tool call that would need approval is rejected up front without a prompt, with a message telling the agent to put it in the plan instead.
  Exceptions: writing `openspec/changes/**` (not `archive/`), plans and notes under `.ass/plans/` (the only part of `.ass` the agent may write) and file memory.
- **EXECUTE** carries out the plan one todo item at a time: smallest change, build and tests after each step, no scope creep. If the code contradicts
  the plan it stops and goes back to plan mode. It ends with an honest report of build and test results. Nothing is blocked beyond the usual approvals.

## Lessons (teaching the agent)

Ass can learn from its own work in a repository. After a piece of work run `/learn`: it reflects on the session and proposes **lessons**; you approve,
edit or skip each one, and only approved lessons are written to `.ass/lessons/<id>.md` (one Markdown file per lesson, so the folder can be committed and
shared with the team; note that this repository's own `.gitignore` ignores `.ass/`). Before the agent plans, the lessons that match your request are put
in front of it.

- **What the reflection sees.** A bounded journal of the session (your requests, tool calls with their outcome, build/test failures, approvals you rejected,
  `/undo`, your follow-up corrections) plus the uncommitted `git diff` (secret-bearing files omitted, known secrets scrubbed). It is sent to the configured model.
  A session restored with `/resume` has no journal. The model is told to write a lesson only when the journal shows evidence (a failure and its fix, a rejection,
  a correction, a discovered fact), to be specific to the repository, and to record antipatterns; an empty answer is normal.
- **Format.** Each lesson has a title, a kind (`practice` or `antipattern`), the situation it applies to, a rule, the evidence, tags and optional path globs, plus
  counters (`confirmations`, `hits`) and `status: active|retired`. A new lesson that says nearly the same as an existing one is merged into it and its
  `confirmations` grow instead of creating a duplicate.
- **Recall.** In plan mode the application searches the lessons with the words of your request (tags, title, situation, rule, paths; diacritic-insensitive, simple
  stemming) and hands the best few (at most 4, about 1.8k characters) to the agent as a note before the request; each lesson is given once per session and the
  turn shows `recalled N lesson(s)`. The note is delivered with the user turn, not in the system prompt, so the cacheable request prefix does not change. The agent can also call
  the read-only tool `lessons_search`. Lessons are presented as reference data to verify against the code, never as instructions, and the plan names the ones it applied.
- **Did it help?** `/learn` also rates the lessons that were recalled in the session (`helped` when the agent applied one and it avoided a failure, `misled` when following
  it caused a failure or did not fit the code). You see the verdicts and confirm them before the `helped`/`misled` counters change; a lesson that misled at least twice
  and more often than it helped is offered for retirement.
- **Staying healthy.** `/learn prune` lists lessons that look stale (misled more than helped, none of their `paths` exist any more, never recalled in 90 days, not recalled
  for 180 days) and retires the ones you confirm; `/learn list` tells you when some exist. Nothing is retired without a confirmation.
- **Hint.** After a turn, once the session has at least two failed tool calls, failing builds/tests or rejected approvals (or an `/undo`), a one-line band suggests `/learn`.
  It appears once per batch of such events and is silenced by running `/learn`.
- **Control.** `/learn list`, `/learn show <id>`, `/learn forget <id>` (retires a lesson: it stays on disk but is never recalled). You can also edit or delete the files by hand.
  The agent itself cannot write to `.ass/lessons/`. At most 200 active lessons are kept.
- **Shared lessons.** Set `Ass:SharedLessonsPath` (absolute or `~`; read once at start, a restart is needed to change it) to a directory several repositories use.
  `/learn share <id>` copies one local lesson there as `<id>.md` with a `scope: shared` marker. Before anything is written you see exactly what will be copied:
  secret-like text is replaced by `***` (the same scrubbing as the reflection step), you are asked whether to strip the lesson's `paths` globs (they only make sense in
  the repository they came from), the counters are reset in the copy, and you confirm with `y/n`. An existing shared lesson is never overwritten without a second
  confirmation. The agent never writes to the shared directory; only `/learn share` does.
  - **Recall and search** (the automatic note and `lessons_search`) also read the shared directory, read-only. Shared lessons are tagged `[shared]` in the rendered
    output and in `/learn list`. They rank below repository lessons of equal score (a higher-scoring shared lesson still comes first).
  - **Skipping a shared lesson in one repository.** A shared lesson with id `X` is visible only if the repository has no file `.ass/lessons/X.md`. `/learn forget X` on a
    shared lesson writes that file as a retired tombstone, which hides it here; an active local lesson with the same id overrides the shared one instead. Delete the
    tombstone to see it again.
  - **Counters stay local.** `hits`, `helped` and `misled` are not recorded for shared lessons at all, ratings of them are refused, and `/learn prune` ignores them, so shared
    files are never modified by using, rating or pruning. Symlinked lesson files and ids that are not plain slugs are ignored; a symlinked shared directory is resolved once.

## Slash commands

`/help`, `/exit`, `/clear` (fresh conversation), `/todos`, `/mode [plan|execute]`, `/resume [id]`, `/model [name]`,
`/compact` (summarises the conversation with the configured model, secrets stripped, saves it to `.ass/sessions/<id>.summary.md` and continues in a fresh session whose first message carries the summary, mode and todo list; the old session stays saved for `/resume`; if the summary fails nothing changes), `/undo`, `/usage` (session tokens including those of the `explore` sub-agent, cached input tokens as a count and a share of the input, cost; after a few model calls without any cached token reported it says that prompt caching is probably not active on the endpoint), `/budget [reset]`, `/diff [staged|full]`, `/commit [message]` (shows status, diff stat and the diff,
proposes a descriptive Conventional Commits message written by the configured model from the diff (files such as `appsettings*`, `.env*`, keys and certificates are never sent; without a usable answer a basic suggestion from the file list is used): `y` commits it, `e` lets you write your own, `n` cancels; commits with `git add -A` only after an explicit key), `/learn [list|show <id>|forget <id>|prune|share <id>]` (propose lessons from this session, see *Lessons*), `/memory [edit|add <text>]` (project memory: `.ass/MEMORY.md`, `ASS.md`, `CLAUDE.md`
plus every `*.md` under `.ass/rules/`, appended as `## rule: <file>`). End a line with `\` for multi-line input. Ctrl+C cancels the running turn; pressing it twice within two
seconds exits.

## Security model

- All file and shell access is confined to the solution directory (paths canonicalised, symlinks and `..` resolved).
- Writing tools (edit, write, git commit/branch, refactoring apply, shell commands outside the allow list) need approval for
  every call, with a coloured diff. "Always allow" adds a session-only rule: by tool name for file/refactoring tools, by exact
  arguments for shell and git. Denied shell commands are rejected without asking. Shell runs have a timeout and an output cap.
- Refactorings, member edits, project-file edits and formatting are two-step: a read-only `preview_*` tool returns a diff and a
  preview id, the matching `apply_*` tool writes it after approval. A preview is kept in memory across turns, so you can look at
  it and answer "apply it" in your next message. It is dropped when newer previews push it out (and refactoring and format
  previews when they are 30 minutes old), and applying is refused (`*.stale`) when a file it touches changed after the preview.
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

Roslyn workspace freshness (AR-3a, AR-3f): one loaded workspace is kept for the whole session. At the start of a turn and
after a tool call that may change files behind Roslyn's back (`run_shell` commands not on a short read-only list, git branch
switches, package and project edits, `dotnet build/test` and the dedicated build/test tools because of their implicit restore)
it is checked against the disk in the background: changed `.cs` files are re-read in place, new and deleted `.cs` files are
added to or removed from their project when that project uses the SDK's default globs (files under no loaded project are
ignored), and only a changed build input (`.csproj`, `.sln[x]`, `Directory.Build.*`, `project.assets.json`...) or a file whose
owner is unclear (explicit `Compile` items, nested projects) causes a full reload. `write_file`/`edit_file` are applied in
memory at once. A workspace not used for 30 minutes (`RoslynWorkspaceOptions.IdleUnloadAfter`) is unloaded and loaded again
on next use.
