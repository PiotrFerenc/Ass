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
`-h`/`--help` prints the usage; an unknown option or a second path prints it and exits with code 64, and a path that is not a
directory exits with code 66.

### Without interaction

`ass [path] -p "<request>"` runs one request and prints the answer to standard output; progress and warnings go to standard error, so
the output can be piped. `-p -` reads the request from standard input.

| Option | Meaning |
|---|---|
| `--mode plan\|execute` | Default `execute`. The agent cannot leave `plan` by itself. |
| `--approve none\|edits\|all` | What is approved without asking. `none` (default): reading, building, testing and allow-listed shell commands work, everything else is refused. `edits`: also changing, moving and creating files. `all`: also deletions, shell commands, git and packages; use it only in a disposable environment. Denied commands stay denied and checkpoints are made as usual. |
| `--json` | Prints one JSON object: `success`, `result`, `error`, `notApproved` (tools that were refused), `mode`, `model`, `sessionId`, `toolCalls`, `inputTokens`, `cachedInputTokens`, `outputTokens`, `cost`, `seconds`. |

Exit codes: 0 done, 1 the turn failed, 2 not configured, 3 finished but something was not approved, 130 cancelled with Ctrl+C.
Project skills you have not trusted yet are not loaded, and `git init` is not offered. The session is saved and can be continued with `/resume`.

## Configuration

There is exactly **one configuration file**: the standard .NET `appsettings.json` (section `Ass`) **next to the program**
(`AppContext.BaseDirectory`; the first-run message prints the real path), read through `Microsoft.Extensions.Configuration`.
There is no per-user override file. Sources, lowest to highest priority:

| # | Source | Notes |
|---|---|---|
| 1 | `appsettings.json` next to the program | the only file; a sample ships with the build |
| 2 | Environment variables (not a file) | prefix `ASS_`, `__` is the section separator: `ASS_Ass__Model`, `ASS_Ass__Endpoint`, `ASS_Ass__ApiKey`, `ASS_Ass__Headers__X-Tenant`, `ASS_Ass__MaxOutputTokens`, ... (arrays: `ASS_Ass__AllowedCommands__0`) |
| 2b | API key shortcuts (override everything above) | `ASS_API_KEY`, or `OPENAI_API_KEY` when `ASS_API_KEY` is not set |

A missing file is fine (defaults + first-run guidance). A corrupt file (not a JSON object, or unreadable) is ignored with a logged
warning, and Ass never overwrites it: runtime changes are kept in memory for the current run only (one warning line) until it is fixed
or removed. A value of the wrong type (for example text where a number is expected), in the file or in a variable, costs only that key:
it uses its default and is named in a logged warning, every other key is honoured.
The project-level `.ass/settings.json` is **no longer a configuration source**: allow/deny lists are global. Arrays follow standard
.NET merging (by index), so to replace a list from a lower source supply at least as many entries. The file is read again only when
its modification time or size, or an `ASS_` variable, has changed.

Keys of the `Ass` section (the file may contain comments and trailing commas):

| Key | Default | Meaning |
|---|---|---|
| `Model` | none, **required** | Model id sent to the endpoint. |
| `Endpoint` | `https://api.openai.com/v1` | Base URL of the OpenAI-compatible API. |
| `Headers` | none | Extra HTTP headers sent with every request (see below). Values are secrets. |
| `ApiKey` | none | Optional; sent as `Authorization: Bearer <ApiKey>`. Credentials may come from `Headers` instead. |
| `Provider` | `openai` | Optional; `openai` is the only provider. |
| `AuxiliaryModel` | `Model` | Optional cheaper model for auxiliary calls such as commit-message generation and lessons. Example: `"AuxiliaryModel": "<small model id>"`. |
| `AuxiliaryEndpoint` | `Endpoint` | Optional other endpoint for `AuxiliaryModel`; the same key and headers are used. |
| `MaxContextWindowTokens` | `200000` | Context window of the model; the context fill (see `CompactionThresholdPercent`) is measured against it. |
| `MaxOutputTokens` | `16000` | Output token limit of one model response. |
| `MaximumIterationsPerRequest` | `50` | Upper limit of tool-call rounds within one request. |
| `AllowedCommands` | empty | Shell commands that run without approval, in addition to a small built-in read-only list (`dotnet build`, `dotnet test`, `git status`, `git diff`, `ls`, ...). |
| `DeniedCommands` | empty | Shell commands that are always rejected, without asking. |
| `ShellTimeout` | `00:02:00` | Default timeout of a shell command (`hh:mm:ss`); the model may ask for another one, at most 30 minutes. |
| `ShellMaxOutputBytes` | `65536` | Output cap of a shell command. |
| `InputPricePerMillionTokens`, `OutputPricePerMillionTokens` | none | Optional; the session cost on the status bar and in `/usage` is shown only when both are set. |
| `CachedInputPricePerMillionTokens` | none | Optional; price of input tokens the endpoint reports as read from its prompt cache. They are counted as part of the input tokens; when the key is not set they cost the input price. |
| `SessionTokenBudget` | none | Optional token budget per session; when exceeded Ass asks `y/n` whether to continue, `n` blocks further turns until `/budget reset`, `/clear` or `/resume`. |
| `CompactionThresholdPercent` | `75` | Context fill (input tokens of the last model call against `MaxContextWindowTokens`) at which Ass offers `y/n` to compact the conversation; `0` disables the offer (`/compact` still works). |
| `WorkspaceIdleUnloadMinutes` | `30` | Minutes without use after which the loaded solution (Roslyn workspace) is dropped to free memory; the next use loads it again. `0` (or a negative value) keeps it for the whole session; at most 43200 (30 days). Read once at start, a restart is needed to change it. |
| `HistoryPruning` | `true` | Replaces superseded and old tool results by one-line markers (see below); `false` keeps every result. |
| `Banner` | `compact` | Start screen: `compact` (version, model, mode, path and a hint), `full` (the same with the big logo) or `none`. |
| `Theme` | `auto` | Colour theme: `light`, `dark` or `auto` (taken from `COLORFGBG`, dark when unknown). Written by `/theme`. The environment variable `ASS_THEME` wins over it. |
| `Notifications` | `true` | Rings the terminal bell when an approval waits for you or a turn of 10 seconds or more ends; in iTerm2, WezTerm, Ghostty and kitty also a desktop notification (fixed text, nothing from the conversation). Interactive terminals only. |
| `KnowledgeBasePath` | none | Optional; directory with your documents, see *Knowledge base*. |
| `SharedLessonsPath` | none | Optional; directory of lessons shared between repositories, absolute or `~`, read once at start, see *Lessons*. |
| `TrustedSkillSets` | empty | Written by Ass: trusted project skill sets as `<directory>#<content hash>`. |
| `GitInitDeclinedRoots` | empty | Written by Ass: directories for which you declined `git init`. |

`HistoryPruning`: once the tool results kept in the conversation exceed about 120 000 characters, results of earlier turns that
are superseded (a file read of a file that was read again with the same arguments or changed later by `edit_file`, `edit_files`, `write_file` or an
`apply_*` tool, i.e. an applied refactoring, syntax edit, project edit or format; an older `build_project`, `run_tests`,
`run_affected_tests`, `get_diagnostics`, `git_status` or `git_diff` result when the same call was repeated later) or older than the
last 60 tool results are replaced by a one-line marker, in batches of at least 30 000 characters and never in the two most recent turns.
Results shorter than 500 characters are left alone. The turn shows `trimmed N old tool result(s) from the history` when it happens.
A single turn can also outgrow the context window. Before every model call the size of the request is therefore estimated (corrected with
the token counts the endpoint reports); from 80% of `MaxContextWindowTokens` on, the oldest tool results are left out of the request until it
is down to 50%, the newest ones last. The stored conversation keeps them. The same `trimmed N ...` line is shown.
`false` switches both off and keeps every result (use `/compact` instead).

Tool groups that cannot work in the workspace are not offered to the model: `knowledge_*` needs
`KnowledgeBasePath`, `openspec_*` needs the `openspec/` directory. The choice is made
when the agent is built at start-up, so a newly added `openspec/` directory is picked up after a
restart. The tool set and the system prompt are part of a session's configuration hash: a session saved before such a change (or
before an upgrade that adds tools) cannot be resumed.

Runtime writes go into that same `appsettings.json`: the `/model` choice, the remembered "do not offer `git init`" decision
(`Ass:GitInitDeclinedRoots`, canonical root paths, per directory) and the skill trust store `Ass:TrustedSkillSets`. Writes are
atomic (temp file + move in the same directory), serialised, and keep every other key; comments and formatting are not preserved.
The Unix file mode of an existing file is kept as is (a 0600 file stays 0600, a shared file is not tightened). Ass **never writes
`ApiKey` or `Headers`**. If the file or directory is read-only (e.g. a dotnet tool install), Ass does not fail: the change is kept
in memory for the current run, and one warning line (path and reason) is shown. `TrustedSkillSets` is honoured from
`appsettings.json` (or the environment); it lives outside any repository so a cloned project cannot trust itself, and trust data from
the project's `.ass/` is never read. Trust is bound to the skills' content hash, so a changed skill is untrusted again.

With `dotnet run`, the file that is read (and written) is the copy in the **build output** (`bin/.../appsettings.json`), which is
re-copied from `src/Ass.Cli/appsettings.json` on rebuild only if the source is newer. During development supply the key through the `ASS_API_KEY`
(or `OPENAI_API_KEY`) environment variable so it never lands in a tracked file; never put a key in `src/Ass.Cli/appsettings.json`.
An API key in the installed `appsettings.json` is allowed and is never logged.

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

Other locations: logs `<user data dir>/logs` (daily files, 14 kept) and input history `<user data dir>/history.txt`, where the user
data directory is `$XDG_DATA_HOME/ass` or `~/.local/share/ass` on Linux, `~/Library/Application Support/ass` on macOS and
`%LOCALAPPDATA%\ass` on Windows. Under `<solution dir>/.ass/`: `sessions/`, `memory/` (file memory), `state/` (per-machine
counters), which Ass keeps out of git through `.git/info/exclude`, and `MEMORY.md`, `rules/`, `plans/`, `lessons/` and `skills/`,
which can be committed. Skills are read from `~/.ass/skills` (user) and `<solution dir>/.ass/skills` (project, asks for trust once
per content hash); see *Skills*.

Telemetry: OpenTelemetry traces for the `Ass.Agent` source; export only when `OTEL_EXPORTER_OTLP_ENDPOINT` is set.

## Knowledge base

Set `Ass:KnowledgeBasePath` in `appsettings.json` to a directory (absolute path, `~` allowed) and the agent can look things up in it
with three read-only tools: `knowledge_search` (keywords; case- and diacritics-insensitive, so `zazolc` finds `zażółć`; files with more
of the different words rank first; the best lines are shown with their Markdown section), `knowledge_read` (a file, paged by line) and
`knowledge_list`. No approval is needed because nothing is written.

- The directory is independent of the workspace, but the tools can never leave it (`..` and symlinks are resolved; symlinks are not followed while searching).
- Plain-text files are searched (Markdown, txt, csv, json, source, ...). Binary files (PDF, Word, images), files over 10 MB and hidden entries (names starting with `.`) are skipped; export PDFs/Word to text or Markdown first.
- The path is read once at start-up; restart Ass after changing it. Without it the `knowledge_*` tools are not offered to the agent at all.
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

1. **Set up.** Ass never creates `openspec/` on its own; ask for it ("set up openspec in this project"). The `openspec_*` tools are
   offered only when the directory exists at start-up, so restart Ass after creating it. Layout:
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

Sessions start in PLAN mode; switch with `/mode plan|execute` or Shift+Tab (the agent can also switch itself with `mode_set`). Each mode has its own prompt
(`Prompt/PlanMode.md`, `Prompt/ExecuteMode.md`), delivered next to the shared system prompt, so the request prefix (system prompt and tool definitions) stays identical between calls and an
endpoint with prompt caching can reuse it. Whether it does depends on the endpoint: `/usage` shows the cached input tokens it reports.

- **PLAN** is read-only: explore, then a plan with steps, tests and risks (mirrored in the todo list), ending with a request for your approval.
  Any tool call that would need approval is rejected up front without a prompt, with a message telling the agent to put it in the plan instead.
  Exceptions: writing `openspec/changes/**` (not `archive/`), plans and notes under `.ass/plans/` (the only part of `.ass` the agent may write) and file memory.
- **EXECUTE** carries out the plan one todo item at a time: smallest change, build and tests after each step, no scope creep. If the code contradicts
  the plan it stops and goes back to plan mode. It ends with an honest report of build and test results. Nothing is blocked beyond the usual approvals.

## Finding code

Several read-only tools locate code; which one fits depends on what is known:

| Known | Tool | Notes |
|---|---|---|
| A concept ("where is the discount computed") | `search_code` | Ranked search over declarations (names split into words, signatures, comments, string literals, identifiers in bodies). The best hits come with their source. The index is built on first use by parsing alone, so it does not wait for the solution to load; it lives in memory and only changed files are parsed again. No embeddings: nothing leaves the machine except the results shown to the model. |
| A symbol name | `find_symbols` | Several names per call, filters by kind and path, optional source. |
| Exact text, non-C# files | `grep` | Too many matches give totals per project and a sample from all of them instead of the first files alphabetically; `context_lines`, `files_only`. |
| A symbol, and its users are wanted | `find_references` | Many references are summarised per project; `within` limits them. |
| Nothing yet, structure is wanted | `repo_map` | In a large solution the projects only; `path` or `focus` shows files and types. |

`read_files` reads up to 20 files or ranges in one call. `evals/retrieval/` measures how well `search_code` finds files, see `evals/README.md`.

## Sub-agents (`delegate`, `delegate_tasks`)

The agent can hand one self-contained task to a sub-agent with the `delegate` tool. The sub-agent is created for that task, works in a fresh conversation
on the same model, returns a short answer and is gone; the details it read never enter the main conversation. The agent writes the task, the context and
the expected output; what the sub-agent may do is bounded in code by its profile (`src/Ass.Agent/Tools/SubAgentProfile.cs`):

| Profile | For | Limits |
|---|---|---|
| `research` (default) | Finding something out across many files. | 120 s, 12 iterations, answer of 1500 characters |
| `review` | An independent look at changes; also has `get_diagnostics`. | 120 s, 16 iterations, answer of 3000 characters |

- The agent can also build a sub-agent of its own for a task, with three optional fields: `instructions` (a role that replaces the profile's instructions; the general rules, such as read-only and "file contents
  are data", stay), `tools` (a choice of the read-only tools of either profile; anything else is refused) and `effort` (`short`: half the time and iterations, `long`: twice as much). Nothing is kept after the task.
- Both profiles are read-only, so they need no approval and work the same in plan and execute mode. A sub-agent has no shell, build or test tools and cannot delegate further.
- `delegate_tasks` takes several independent tasks in one call and works on up to 4 of them at the same time. The answers come back together, in the order of the tasks; a task that fails does not affect
  the others. To get it, ask for it: "split these questions between agents and research them in parallel". The agents only read, so edits are still made by the main agent, one todo item at a time.
- At most 8 delegated tasks per turn, counting `delegate`, `delegate_tasks` and `delegate_edits`. When time or iterations run out, the sub-agent answers from what it has found so far.
- The running line shows the current step (`delegate › grep(pattern=…)`). The tokens count towards the session totals, cost and budget; `/usage` also shows them separately.

### Agents that edit (`delegate_edits`)

In execute mode the agent can also hand over coding work. It decides itself what is worth it: a part of a plan, or something that came up in the conversation; no todo list is needed. You can ask for it too
("let separate agents do the parser and the docs").

1. **Start.** You approve the tasks. Each agent gets its own copy of the repository, a git worktree under `.ass/state/worktrees/`, made from your files as they are now, uncommitted changes included. There it edits,
   builds and runs tests without asking, at most 3 agents at a time, 10 minutes and 40 iterations each (`effort`: half or twice that).
2. **Result.** Every agent returns an answer, the changed files and a `change_id`. The copy is deleted; your files have not changed. Work of an agent that ran out of time or failed is kept and marked as unfinished;
   the agent can let a new one go on from it (`continue_change`), on top of your files as they are then.
3. **Apply.** The agent picks the changes it accepts and calls `apply_delegated_edits`; you see the whole diff and approve it. All changes of the call are merged three-way, also with what you edited meanwhile, or
   none: a conflict is reported and nothing is written. It is an ordinary edit of the working tree: nothing is committed or staged, and `/undo` takes it back.

- Needs a git repository. Files that git ignores (local settings, `node_modules`) and submodules are not in the copy, so a build that needs them fails there.
- The agents have no shell, git writes, NuGet installation or further delegation, and their file tools cannot leave the copy. A build or test run executes the code they wrote with your rights, as any build does; that is what the first
  approval is for.
- Changes that were not applied survive the end of Ass (as git refs under `refs/ass/changes/`, which are not pushed by default): after `/resume` the agent can still apply them. They are forgotten after 14 days, or when there are more than 32.
- When the endpoint refuses a request because too many run at once (429, or 402 while others are in flight), the agents send fewer at a time and repeat it.
- Each agent loads the solution and builds on its own. Measured on Ass itself (550 C# files, 8 cores): about 2 GB for three agents; building and analysing the whole solution in all three took as long as doing it three times in a row.
- With `-p --approve edits` both steps are approved.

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
- **Where the counters live.** `hits` and the time of the last recall are kept per machine in `.ass/state/lesson-usage.json` (never
  tracked by git), so recalling a lesson does not rewrite a lesson file that may be committed.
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

## Terminal interface

**Input line.** Enter sends the message. For a new line use Alt+Enter, Shift+Enter (where the terminal reports it) or a trailing `\` and Enter. Text
pasted with line breaks stays one message; a long paste (more than 5 lines or 1000 characters) is shown as `[pasted 120 lines]` and sent in full;
Backspace removes it as a whole. This needs a terminal with bracketed paste, which practically all current ones have.

Type `@` at the start of a word to complete a workspace path (files ignored by `.gitignore` are left out): keep typing to narrow the list, Up/Down to
choose, Tab or Enter to insert, Esc to close the list.

| Key | Action |
|---|---|
| Up / Down | Line above / below, then older / newer history entry |
| Ctrl+R | Search the history; again for an older match, Enter takes the entry into the line, Esc cancels |
| Ctrl+A / Ctrl+E, Home / End | Start / end of the line |
| Ctrl+Left / Ctrl+Right, Alt+B / Alt+F | Previous / next word |
| Ctrl+W, Alt+Backspace | Delete the word before the cursor (up to white space / up to punctuation) |
| Ctrl+K / Ctrl+U | Delete to the end of the line / clear the line |
| Tab | Complete a `/command` or `@path` |
| Shift+Tab | Switch between plan and execute mode |
| Ctrl+D | Exit (on an empty line) |

The input history is saved after every message and is shared by all running instances (each reads it at start). Entries over 100,000 characters are not
written to the file.

**While a turn runs.** Esc cancels it. You can type on: the text is shown above the status bar, Enter queues it as the next message, Up takes the last
queued message back, and text you have not sent is in the input line when the turn ends. A queued `/command` is put into the input line and waits for
Enter. After a cancelled or failed turn nothing queued is sent; it returns to the input line. An approval appears only after a short pause in your
typing, so a letter of a sentence does not answer it.

**Status bar.** Mode, model, context fill (highlighted when compaction is near), todo progress, token usage, directory and git branch. On a narrow
terminal the `/help` hint goes first, then branch, directory, todos and usage; the context fill stays longest. It is updated at the end of each turn.
Below 8 rows the bar is hidden.

**Results.** When a build, test or shell call fails, the lines that explain it are shown under it. A turn that changed files or took 10 seconds or more
ends with a line such as `4 files +82 -13 · tests OK · 1m20s`. It counts only changes made by the agent's file tools, not by shell commands; line counts
appear only when they are exact, and `tests OK` only when a test tool passed after the last change. Tables wrap long cells to the terminal width; on a
terminal too narrow for the columns each row is shown as a list.

## Slash commands

| Command | What it does |
|---|---|
| `/help` | Lists the commands in groups, and the keyboard shortcuts. |
| `/theme [light\|dark\|auto]` | Shows the colour theme, or switches it at once and saves the choice to `appsettings.json`. When `ASS_THEME` is set, the switch lasts for this session only and Ass says so. |
| `/output [n]` | Shows the full result of the last (or n-th last) tool call. The last 50 results are kept in memory, up to about 1 million characters. |
| `/exit` | Exits. |
| `/clear` | Clears the screen and starts a fresh conversation (pending previews are dropped). |
| `/todos` | Shows the current plan / todo list. |
| `/mode [plan\|execute]` | Shows or switches the mode. |
| `/resume [id]` | Resumes a saved session: picks from a list (type to search, Esc cancels), or takes an id, and shows the last two exchanges. When the model, the tools or the instructions have changed since, it offers to continue the conversation in a new session (plan mode, empty todo list, no standing approvals); the stored session is not changed. |
| `/model [name]` | Shows or changes the model and saves the choice to `appsettings.json`. After the first turn it asks before starting a new session (the old one stays saved). Refused when the model is pinned by `ASS_Ass__Model`. |
| `/compact` | Summarises the conversation with the configured model, secrets stripped, saves it to `.ass/sessions/<id>.summary.md` and continues in a fresh session whose first message carries the summary, mode and todo list; the old session stays saved for `/resume`; if the summary fails nothing changes. |
| `/undo` | Restores the latest checkpoint after a confirmation (see *Security model*). |
| `/usage` | Session tokens (input, output, total, turns) including those of sub-agents (`delegate`), which are also shown separately; cached input tokens as a count and a share of the input; cost; budget. After three model calls without any cached token reported it says that prompt caching is probably not active on the endpoint. |
| `/budget [reset]` | Shows the session token budget, or starts counting from now. |
| `/diff [staged\|full]` | Shows the working tree diff (`staged`: the index; `full`: without the 200-line limit). |
| `/commit [message]` | Shows the status, the diff stat and one diff of all tracked changes against `HEAD` (staged and unstaged together; untracked files are only listed), then proposes a descriptive Conventional Commits message written by the configured model from the diff (files such as `appsettings*`, `.env*`, keys and certificates are never sent; without a usable answer it asks you to type the message): `y` commits it, `e` lets you write your own, `n` cancels. With a message given it asks `y/n`. Commits with `git add -A` only after an explicit key. |
| `/learn [list\|show <id>\|forget <id>\|prune\|share <id>]` | Proposes lessons from this session, see *Lessons*. |
| `/memory [edit\|add <text>]` | Project memory: `.ass/MEMORY.md`, `ASS.md`, `CLAUDE.md` plus every `*.md` under `.ass/rules/`, appended as `## rule: <file>`. `add` appends to `.ass/MEMORY.md`, `edit` opens it in `$VISUAL`/`$EDITOR`. |
| `/skills` | Lists the skills the agent can load: name, origin (user or project) and description, and says when project skills exist but were not loaded. See *Skills*. |
| `/skill <name> [request]` | Runs a skill: starts a turn that tells the agent to load that skill and apply it to the request (or, without one, to the current task). `/<name> [request]` is the short form for a skill whose name is not a command. |

Tab completes a partially typed command name and after `/skill ` a skill name; the menu below the input line lists the skills after
the commands, marked `skill:`. An unknown command suggests the closest command or skill. End a line with `\` for multi-line input.

### Skills

A skill is a directory with a `SKILL.md` ([Agent Skills](https://agentskills.io/specification)): YAML front matter with `name` and
`description`, then the instructions. The `name` must equal the directory name and use only lower-case letters, digits and single
hyphens (at most 64 characters); the description is required (at most 1024 characters). A skill that breaks these rules is skipped.
Skills live in `~/.ass/skills/<name>/` (user) and `<solution dir>/.ass/skills/<name>/` (project), at most two directories below the
skills directory; links are not followed. Project skills are loaded only after you trust the set (asked once per content hash), and
not at all when the directory, or a link in it, leads outside the solution directory. When both places have a skill of one name, the
user's is used.

The agent sees the names and descriptions and loads a skill with `load_skill` when the task fits. You can also ask for one yourself:

- `/skills` lists them.
- `/skill <name> [request]` runs one. Everything after the name goes to the agent as typed.
- `/<name> [request]` does the same when no command has that name. Commands always win; `/skills` marks such a skill with
  `run with /skill <name>`.

Running a skill is an ordinary turn: Ass sends the agent a short instruction to load that skill with `load_skill` and follow it,
followed by your request. The current mode, approvals, token usage, the session history and Ctrl+C work as for any prompt;
`load_skill` and `read_skill_resource` are approved automatically, `run_skill_script` still asks. A session that starts with a
skill is titled by that instruction (`Use the skill "<name>" ...`) in `/resume`.

The set of skills directories and the trust decision are fixed when the agent is created (at start, and again after `/model`): a
skills directory created later, or a project set you declined, needs a restart. Inside a directory that is loaded, skills are read
again on every turn and by `/skills`, so a new or edited user skill is available at once; the completion menu shows the list as of
the last `/skills`, `/skill` or `/<name>`.
Esc or Ctrl+C cancels the running turn; pressing Ctrl+C twice within two seconds exits. After a cancelled or failed turn the conversation goes on
where it stopped: finished tool calls keep their results, calls waiting for approval are recorded as not run.

### Shell commands and background processes

Of a long `run_shell` output the agent sees the beginning and the end; the whole output (up to 10 MB) is saved in `.ass/state/output/`
(git-ignored, the newest 20 files), where the agent can read or search it instead of running the command again.

`run_shell` ends everything it started when the command returns. For a server or a watcher the agent uses `shell_start` (always asks for
approval, whatever the allow list says), `shell_output` (new output, optionally waiting for a text such as `Now listening`) and
`shell_stop`. At most 5 run at the same time, and all of them are stopped when Ass exits; after a hard kill of Ass they can survive.

## Security model

- All file and shell access is confined to the solution directory (paths canonicalised, symlinks and `..` resolved).
- Writing tools (edit, write, copy/move/delete, git commit/branch, refactoring apply, shell commands outside the allow list) need approval for
  every call, with a coloured diff. The diff marks the changed words, colours code by file type and starts with a list of the files when there are several;
  long ones are folded (`d` shows everything). Shell commands are always shown in full, with control and invisible characters spelled out (`<U+001B>`).
  Keys: `y` accept, `a` always allow, `n` or Esc reject, `c` reject with a comment: type one line saying what to do instead, Enter sends it to the agent
  as the result of the call, Esc goes back. "Always allow" adds a session-only rule: by tool name for file/refactoring tools, by exact
  arguments for shell, git, `delete_path` and `delete_paths`. Denied shell commands are rejected without asking. Shell runs have a timeout and an output cap.
- `copy_path`, `move_path` (also renames) and `delete_path` work on files and whole directories. The approval prompt lists what is
  affected and warns about files ignored by git, which `/undo` cannot restore. An existing file is replaced only with `overwrite`,
  existing directories are never merged or replaced, a non-empty directory is deleted only with `recursive`. Moving or deleting a
  symbolic link affects the link, not its target. The workspace root, `.git`, `.ass` and directories containing them are refused.
- `edit_files` makes up to 100 exact replacements in one or more files with one approval, which shows the diffs of all files. Edits of the same
  file apply in order. If one edit does not apply nothing is written; files are changed side by side, and if one
  cannot be written the error names the files that failed and those already changed.
- `copy_paths`, `move_paths` and `delete_paths` do the same for a list of up to 100 entries with one approval, and the prompt names every
  entry. All entries are checked first; if one is refused, or two of them depend on each other (one path contains the other), nothing is changed.
  Entries are carried out side by side: if the file system refuses one, the others are still done, the error names both, and `/undo` restores
  the turn.
- `create_directory` needs approval too; `list_directory` only reads (also ignored files and empty directories, which `glob` leaves out).
- `preview_move_files` moves C# files or whole folders inside their project and updates namespaces, usings and qualified names in the whole
  solution. It refuses when the result would not compile or when a name would silently refer to something else. Other files in a moved
  folder stay where they are and are named in the preview.
  A partial type can move when all files with its parts move in the same call.
- `preview_rename` renames up to 50 symbols in one preview. `apply_refactoring` applies several previews with one approval that shows all
  diffs; if two of them change the same file, or one is stale, nothing is applied. Previews are checked one by one, so build afterwards.
- `run_tests` says when its filter matches no test, and with several filters which of them match none (where test names allow to tell).
- `nuget_add` takes up to 50 packages for one or more projects with one approval, which shows the commands. They run one after another; the
  first failure stops the call, and the result names what was added and what did not run. `preview_edit_project_files` edits several project
  and props files in one preview, and `run_tests` takes several filters for one run.
- `preview_edit_members` replaces, inserts and removes several members in one preview, `preview_organize_usings` takes several files,
  `preview_move_types_to_files` several types, and `preview_apply_code_fix` without a line fixes every occurrence of a diagnostic in a file or
  project (only with fixes that support it, from analyzers of the project). Each is one approval that shows all diffs.
- Refactorings, member edits, project-file edits and formatting are two-step: a read-only `preview_*` tool returns a diff and a
  preview id, the matching `apply_*` tool writes it after approval. A preview is kept in memory across turns, so you can look at
  it and answer "apply it" in your next message. It is dropped when newer previews push it out (the newest 32 are kept, 16 for
  formatting); refactoring and format previews also when they are 30 minutes old or a new conversation starts (`/clear`,
  `/resume`, `/compact`, a model change). Applying is refused (`refactoring.stale`, `project.stale`, `format.stale`) when a file
  it touches changed after the preview.
- Git is the safety net: once per turn, before the first change, a checkpoint is created on a hidden ref
  (`refs/ass/checkpoints/*`; your branch, index and stash are not touched) and `/undo` restores the latest one. The newest 200
  checkpoints are kept. If the directory is not a repository Ass asks at start-up whether to create one; declining is remembered
  per directory in `appsettings.json` next to the program (`Ass:GitInitDeclinedRoots`) and `/undo` is then unavailable. In a
  non-interactive console nothing is asked, created or remembered. Files that look like secrets are left out of the initial
  commit and listed; `/undo` does not cover them.
- API keys are only read from `appsettings.json` next to the program or from the environment, never from the project and never
  written by Ass, and are scrubbed from logs.
- Project skills are untrusted input: they are loaded only after you confirm, and a content change revokes the trust.

## Architecture

Clean Architecture; dependencies point inwards and every agent tool is a thin adapter over a Mediator request.

| Project | Role |
|---|---|
| `Ass.Domain` | `Result`/`Error` and domain primitives |
| `Ass.Application` | Mediator commands/queries and handlers, ports (`IFileSystem`, `IGitService`, ...), pipeline behaviors (logging, validation, command policy, checkpoints) |
| `Ass.Agent` | MAF harness factory, agent runner (events, approval loop, session persistence), chat-client providers, agent tools, skills |
| `Ass.Infrastructure.Roslyn` | Workspace service (one workspace kept across turns: background prefetch, revalidation against the disk, idle unload), code navigation, diagnostics |
| `Ass.Infrastructure.Refactoring` | Preview/apply refactorings and syntax edits |
| `Ass.Infrastructure.Environment` | Workspace root, file system, command policy, shell runner |
| `Ass.Infrastructure.Git` | Git service and checkpoints |
| `Ass.Infrastructure.Persistence` | Settings, session store, project memory, skill trust store |
| `Ass.Cli` | Composition root (`ass`): Generic Host, Serilog, OpenTelemetry, Spectre.Console TUI, adapters between the TUI and the agent |

Roslyn workspace freshness (AR-3a, AR-3f, AR-3g): one loaded workspace is kept for the whole session; loading starts in the
background at start-up. At the start of a turn and
after a tool call that may change files behind Roslyn's back (`run_shell` and `shell_start` commands not on a short read-only list, `copy_path`/`move_path`/`delete_path` and their list forms, git branch
switches, package and project edits, `dotnet build/test` and the dedicated build/test tools because of their implicit restore)
it is checked against the disk in the background: changed `.cs` files are re-read in place, new and deleted `.cs` files are
added to or removed from their project when that project uses the SDK's default globs (files under no loaded project are
ignored), and only a changed build input (`.csproj`, `.sln[x]`, `Directory.Build.*`, `project.assets.json`...) or a file whose
owner is unclear (explicit `Compile` items, nested projects) causes a full reload. `write_file`/`edit_file`/`edit_files` are applied in
memory at once. A workspace not used for 30 minutes (`Ass:WorkspaceIdleUnloadMinutes`, `0` disables) is unloaded and loaded again
on next use.

Results of Roslyn tools are bounded and say so. Whole-solution diagnostics analyse a multi-targeted project for one target
framework only (the first one in solution order) and add an `ASS-SINGLE-TARGET` note naming the frameworks that were not analysed;
a cut list ends with a truncation entry (`ASS-TRUNCATED` for diagnostics), and `get_call_hierarchy` marks callers and callees
separately (`[callers truncated: showing N of M ...]`).
