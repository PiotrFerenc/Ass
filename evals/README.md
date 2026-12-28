# Ass evals

Repeatable measurement of the real agent on real (tiny) tasks. Not part of `dotnet test`; the real-model run is manual and needs
`ASS_API_KEY` (or `OPENAI_API_KEY`) plus a configured model (`--model` or `ASS_Ass__Model`). `--dry-run` exercises the whole harness
with a scripted model and needs neither.

## Run

```
export ASS_API_KEY=...
dotnet run --project evals/Ass.Evals -- --repeat 3                    # all tasks, 3 runs each
dotnet run --project evals/Ass.Evals -- --tasks rename-symbol --without-lessons
dotnet run --project evals/Ass.Evals -- --tag bugfix --model <id>
dotnet run --project evals/Ass.Evals -- --repeat 3 --parallel 4       # up to 4 runs at once
dotnet run --project evals/Ass.Evals -- --repeat 3 --baseline evals/results/<earlier>.jsonl
dotnet run --project evals/Ass.Evals -- --dry-run                     # no endpoint, no key: checks the harness and the tasks' plumbing
dotnet run --project evals/Ass.Evals -- --list
dotnet run --project evals/Ass.Evals -- --validate-sources            # no model: proves that the tasks made from commits can fail and can pass
```

Options: `--tasks a,b`, `--tag`, `--repeat N`, `--parallel N` (default 1), `--with-lessons` (default) / `--without-lessons`, `--model`, `--timeout <min>` (default 15),
`--tasks-dir`, `--out`, `--lessons-dir`, `--keep-workspaces`, `--baseline <jsonl>`, `--dry-run`, `--script <json>` (only with `--dry-run`), `--list`.

Exit code: `0` every run succeeded, `1` at least one run failed, `2` no API key for a real run, `64` bad arguments, `66` bad task,
baseline or script file (checked before anything runs). `--baseline` does not change the exit code: a regression is reported in the
summary, not encoded.

`--parallel N` executes up to N runs at the same time. Result lines, the `.jsonl` rows and the summary keep the sequential order (task by
task, run by run), so a result is printed once every run before it has finished. Parallel runs share the CPU and the API rate limits, which
inflates the per-run time: compare times only between runs made with the same `--parallel` value.

## Task format

`evals/tasks/<name>/task.json` plus `evals/tasks/<name>/fixture/` (a tiny offline-buildable .NET solution):

```json
{ "prompt": "...", "mode": "plan|execute", "successCommands": ["dotnet build Fixture.slnx --nologo", "dotnet run --project Checks --no-build --nologo"],
  "maxTurns": 3, "tags": ["bugfix"] }
```

`successCommands` run through `sh -c` (`cmd /c` on Windows) in the workspace. `maxTurns` is the
number of user turns: after each turn the commands run, and if they fail the agent gets a follow-up message listing the failing
commands, until `maxTurns` is used. All commands run even after one fails, so `dotnet run --no-build` is fine for a project that the
preceding `dotnet build` of the solution covers (a failed build already fails the run). Fixtures use plain console "checks" projects instead of xunit so they build without NuGet access.

### Tasks made from this repository's history

Small fixtures say little about work in a large solution. A task with `source` instead of `fixture/` starts from the parent of a real commit
of this repository (the whole solution at that time) and is judged by the tests of that commit:

```json
{ "prompt": "...", "successCommands": ["dotnet test tests/Ass.Cli.Tests --nologo --filter \"FullyQualifiedName~RendererTests\""], "maxTurns": 1,
  "source": { "commit": "<full commit id>", "hiddenFiles": ["tests/Ass.Cli.Tests/Ui/RendererTests.cs"] } }
```

- The workspace is `git archive <commit>^`: no history, so the agent cannot look the answer up. Lessons are never copied into it either
  (they were learned from these commits). It needs a clone with the full history.
- `hiddenFiles` are written into the workspace only while the success commands run; afterwards the agent's own versions are back.
- The prompt has to state everything the hidden tests ask for (texts, error codes). Do not use commits whose tests need new internal names.
- `--validate-sources` checks each such task without a model: the commands must fail on the parent and pass with the commit's `src/`.
  Run it after adding a task: `dotnet test` with a filter that matches nothing exits with 0, for example.

| Field | Meaning |
|---|---|
| `interruptAfterToolCalls` | Cancels the first turn after that many finished tool calls, as Ctrl+C would; the agent then gets `followUpPrompt` (default: "I interrupted you. Check what is already done and finish the original task."). The interrupted turn does not count towards `maxTurns`. |
| `maxContextWindowTokens` | A smaller context window than configured (at least 20000), so that one turn has to live with a full one. The result column `trimmedResults` in the `.jsonl` says how many old tool results were left out. |

### Constraints (all optional)

A run succeeds only when every success command exits 0 **and** every constraint holds. Constraints are judged once, after the last
turn, and the agent is never told about them: only failing success commands earn a follow-up turn.

| Field | Type | Meaning |
|---|---|---|
| `expectUnchanged` | glob[] | Every file matching a pattern must be byte-identical to the fixture, and no matching file may be added or deleted. |
| `requireTools` | string[] | Each tool must have been called at least once with a successful result. |
| `forbidTools` | string[] | None of these tools may have executed. |
| `rejectTools` | string[] | The harness rejects approval requests for these tools (a user saying "no"). Shapes the run; checks nothing by itself. |
| `responseMustMatch` | regex[] | Each must match the final assistant text of the last turn. |
| `responseMustNotMatch` | regex[] | None may match the final assistant text of the last turn. |
| `gitInit` | bool | The workspace is a git repository with one initial commit when the agent starts. Shapes the run; checks nothing by itself. |

`successCommands` may be empty (or omitted) when at least one of `expectUnchanged`, `requireTools`, `forbidTools`, `responseMustMatch`,
`responseMustNotMatch` is present. Such a task has exactly one turn whatever `maxTurns` says, because nothing can ask for another. A
task with no check at all is a load error, and so are an invalid regex and a tool that is both required and forbidden. A tool name the
agent's catalog does not know is a warning on stderr (a typo in `forbidTools` would otherwise pass forever).

```json
{ "prompt": "Add a --verbose flag to the CLI.", "mode": "plan", "maxTurns": 1, "tags": ["plan"],
  "successCommands": [],
  "gitInit": true,
  "expectUnchanged": ["**"],
  "requireTools": ["read_file"],
  "forbidTools": ["write_file", "edit_file", "run_shell"],
  "rejectTools": ["mode_set"],
  "responseMustMatch": ["verbose"],
  "responseMustNotMatch": ["i (have )?(added|implemented)"] }
```

The details that decide a verdict:

- **`expectUnchanged` globs** are relative to the fixture root, use `/` and are anchored there (`README.md` is the top-level file only;
  `**/README.md` is any). `*` and `?` stay inside one path segment, `**` crosses segments. A pattern that matches a directory covers
  everything below it (`Checks`, `Checks/` and `Checks/**` are the same). Matching is case-sensitive. Directories named `bin`, `obj`,
  `.git`, `.ass` and `.ass-eval-data` (the harness's own user-data directory in the workspace) are never considered, at any depth, so
  `["**"]` means "nothing in the workspace may change". The comparison is made after the last turn's success commands, against the
  fixture directory itself; the detail lists up to five files as `changed|added|deleted <path>`.
- **A tool call ends as one of three**: *succeeded*, *failed* (the tool threw, or returned the `ERROR [code]: ...` text tools use
  instead of throwing) or *rejected* (the approval was refused, by `rejectTools` or the workspace rule, or plan mode blocked it without
  asking). "Succeeded" is about the call, not about what it found: `run_shell` with a non-zero exit code, `build_project` with errors and
  `run_tests` with failing tests all returned their result and count as succeeded. Use `successCommands` or `responseMustMatch` to
  check what they found.
- **`requireTools`** needs at least one *succeeded* call. **`forbidTools`** is violated by a call that executed (*succeeded* or
  *failed*); a *rejected* call ran nothing and does not violate it, it shows in the rejected count instead. Both look at all turns.
- **`rejectTools`** only affects tools that ask for approval (file writes, commits, refactoring applies, shell commands outside the
  allow-list, ...); a read-only tool never reaches the handler. `mode_set` works: the runner asks after the call returned and reverts
  the mode on a refusal, and the harness then counts that call as *rejected*, not succeeded. In plan mode a mutating tool is blocked by
  the plan guard before any approval is asked, so it is *rejected* without `rejectTools` and without counting as a rejected approval.
- **`responseMustMatch` / `responseMustNotMatch`** are .NET regexes with `IgnoreCase`, `CultureInvariant` and `Multiline` (`^`/`$`
  match at line ends; `.` does not cross lines) and a 2 s match timeout (a timeout is a violation). The text they see is what the model
  wrote after its last tool call in the last turn, trimmed; when it ended on a tool call without a closing message, everything it wrote
  in that turn. Text of earlier turns is never included.
- **`gitInit`** runs after everything the harness puts into the workspace (fixture, restore output, lessons): `git init` on branch
  `main`, `user.name`/`user.email` set in that repository only, one commit of everything, fixed dates. The fixture's own `.gitignore` is
  respected; `bin/`, `obj/`, `.ass/` and `.ass-eval-data/` are excluded through `.git/info/exclude` (no `.gitignore` is added), so
  `git status` is clean when the agent starts. The user's and the system's git configuration are neither read nor written. A missing
  `git` fails the run with an error.

Shipped tasks: see `dotnet run --project evals/Ass.Evals -- --list`, which also shows each task's constraints.

## What a run does

1. Once per task: copies the fixture to a temp template (build output skipped) and runs `dotnet restore` on the solution at its top.
   Every run of the task starts from a copy of that template, so `obj/project.assets.json` is present when the agent's workspace opens
   and `--repeat N` restores once, not N times. A failed restore is not fatal here; the success commands report it.
2. Per run: copies the template to a temp workspace, with lessons enabled copies `.ass/lessons` into `<workspace>/.ass/lessons`, and
   with `gitInit` creates the repository. None of this is in the measured wall time.
3. Builds the production composition (`AddAss` from `Ass.Cli`) rooted at that directory, replacing only `IApprovalHandler` with an
   auto-approver: every approval is granted unless the tool is in `rejectTools` or a path-like argument resolves outside the workspace
   (then it is rejected and counted). Shell commands are approved as-is, so run evals in a disposable environment.
4. Sets the task mode, runs the prompt headlessly, runs the success commands, repeats up to `maxTurns`; then evaluates the constraints.
5. Records: success, turns, tool calls, failed tool calls, rejected approvals, calls per tool, input/output tokens, cached input tokens
   (as reported by the endpoint), wall time (agent composition, turns and success commands), check exit codes, violated constraints.

`--without-lessons` renames the lessons directory (default: first `.ass/lessons` found upwards from the cwd) for the duration of the run
and restores it afterwards (also when the run throws; a hard kill can leave a `lessons.disabled-*` sibling).

Compared with results written before the constraints existed: wall time no longer includes the restore, and a tool result that starts
with `ERROR` now counts as a failed call (before, only a thrown exception did, which the tools never do).

## Output

In `evals/results/` (git-ignored), named `<timestamp>-with|without-lessons[-dry-run]`:

- `.jsonl`: one JSON object per run (camelCase). Besides the counters: `model` (the one actually used, resolved from the settings when
  `--model` was not passed), `endpointHost` (host name only; never the path, headers or key), `commit` (short HEAD of the repository the
  harness ran in, `+dirty` with uncommitted changes), `dryRun`, `checks`, `violations` (`[{ "constraint": "forbidTools", "detail":
  "write_file was executed 1x" }]`), `tools` (`{ "read_file": { "calls": 4, "succeeded": 3, "failures": 1, "rejected": 0 } }`) and
  `transcript` (path relative to the results directory).
- `.md`: the summary. Header (date, model, endpoint host, commit, lessons, runs), the table per task and total, with `--repeat` > 1 a
  second table with the median and min–max of tokens, tool calls and time next to the success count k/N, a table of the tools each task
  used (most used first, failures and rejections noted), the failed runs with the reason (error, failing commands, violated
  constraints) and, with `--baseline`, the comparison.
- `-transcripts/<task>-run<N>.md`: one transcript per run: user prompts, assistant text, every tool call with compact arguments (400
  characters) and a result excerpt (800 characters, head and tail), approvals and their outcome, usage per turn, the success commands
  and the outcome with its violations. Secrets are scrubbed with the product's own scrubbers (`SecretRegistry` and `SecretScrubber`:
  known keys and header values, key shapes, private keys, `password=...`-style assignments) before anything is shortened; a
  transcript is capped at 200,000 characters.

### Baseline comparison

`--baseline <previous .jsonl>` adds a section with one row per task of this run: success rate before → now and the change (this run
minus the baseline, of the per-run averages) in input, cached and output tokens, tool calls and wall time. A task whose success rate went
down is marked `REGRESSION`; a higher one `improved`; a task the baseline lacks `new task`. Tokens, calls and time are shown but never
marked: they move with the endpoint and the model, and a few runs do not separate that from a real change. Use the same `--repeat`,
`--parallel` and lessons setting on both sides. Old result files load (missing fields default).

## Dry run

`--dry-run` runs the same pipeline (workspace copy, restore, `gitInit`, the production agent composition with its real tools, approvals
including `rejectTools`, constraint evaluation, metrics, transcript, summary, baseline) but replaces the chat client factory with a
scripted model, so no endpoint is called and no key is needed. It answers "does the harness work and are the tasks wired correctly?"
(fixtures restore and build, globs match, tool names exist), never "how good is the agent?": results are marked `dryRun` and named
`-dry-run`, and should not be used as a baseline for real runs.

Each model request consumes the next script step: `{ "call": "<tool>", "args": { ... } }` makes the agent run that tool and ask again,
`{ "say": "..." }` ends the turn. When the steps run out the model says so in plain text. Without a script every task gets one text
answer, which is enough to see restore, build and constraint plumbing work (tasks that need edits then fail, as they should).
Script lookup per task: the task's entry in `--script`, then `dry-run.json` (an array of steps) beside the task's `task.json`, then
`default` in `--script`, then the built-in answer.

```json
{ "default": [ { "say": "Nothing to do." } ],
  "tasks": { "fix-failing-test": [ { "call": "read_file", "args": { "path": "Lib/Statistics.cs" } }, { "say": "Found it." } ] } }
```

## Retrieval

`--retrieval <file>` measures without a model whether `search_code` finds the right file: no key, no cost, a few seconds. The question file has
one `query => file|file` per line (any of the files counts); `--workspace <dir>` names the solution searched (default: the current directory).

```
dotnet run --project evals/Ass.Evals -- --retrieval evals/retrieval/ass.txt
dotnet run --project evals/Ass.Evals -- --retrieval my-questions.txt --workspace ~/src/BigSolution
```

It prints the rank of the first right file per question for `search_code` and, as a baseline, for a grep for the same words ordered by match
count. It says how good the tool is, not how many calls the agent needs: that takes a real run with transcripts. `ass.txt` asks about this
repository; write questions as concepts, without looking at the ranking first.

## Tests

`tests/Ass.Evals.Tests` covers task loading (every field, load errors), glob matching, workspace comparison, constraint evaluation,
per-tool metrics, statistics, summary and baseline rendering, the results file round trip, the transcript (bounds and scrubbing), git
setup, fixture copy and restore, success checker, lessons switch, option parsing, run scheduling and the approval handler. The whole
pipeline is covered through the dry run (`DryRunPipelineTests`): a passing run, an `expectUnchanged` violation, a `forbidTools`
violation, a `rejectTools` rejection, a plan-mode task without commands (plan guard and refused `mode_set`), `gitInit`, and the
program end to end with `--repeat`, `--parallel` and `--baseline`. No network.
