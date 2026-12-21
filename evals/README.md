# Ass evals

Repeatable measurement of the real agent on real (tiny) tasks. Not part of `dotnet test`; the real-model run is manual and needs
`ASS_API_KEY` (or `OPENAI_API_KEY`) plus a configured model (`--model` or `ASS_Ass__Model`).

## Run

```
export ASS_API_KEY=...
dotnet run --project evals/Ass.Evals -- --repeat 3                    # all tasks, 3 runs each
dotnet run --project evals/Ass.Evals -- --tasks rename-symbol --without-lessons
dotnet run --project evals/Ass.Evals -- --tag bugfix --model <id>
dotnet run --project evals/Ass.Evals -- --repeat 3 --parallel 4       # up to 4 runs at once
dotnet run --project evals/Ass.Evals -- --list
```

Options: `--tasks a,b`, `--tag`, `--repeat N`, `--parallel N` (default 1), `--with-lessons` (default) / `--without-lessons`, `--model`, `--timeout <min>` (default 15),
`--tasks-dir`, `--out`, `--lessons-dir`, `--keep-workspaces`, `--list`. Exit code 0 only when every run succeeded.

`--parallel N` executes up to N runs at the same time. Result lines, the `.jsonl` rows and the summary keep the sequential order (task by
task, run by run), so a result is printed once every run before it has finished. Parallel runs share the CPU and the API rate limits, which
inflates the per-run time: compare `Avg time (s)` only between runs made with the same `--parallel` value.

## Task format

`evals/tasks/<name>/task.json` plus `evals/tasks/<name>/fixture/` (a tiny offline-buildable .NET solution):

```json
{ "prompt": "...", "mode": "plan|execute", "successCommands": ["dotnet build Fixture.slnx --nologo", "dotnet run --project Checks --no-build --nologo"],
  "maxTurns": 3, "tags": ["bugfix"] }
```

`successCommands` run through `sh -c` (`cmd /c` on Windows) in the workspace; a run succeeds when all exit with 0. `maxTurns` is the
number of user turns: after each turn the checks run, and if they fail the agent gets a follow-up message listing the failing
commands, until `maxTurns` is used. All commands run even after one fails, so `dotnet run --no-build` is fine for a project that the
preceding `dotnet build` of the solution covers (a failed build already fails the run). Fixtures use plain console "checks" projects instead of xunit so they build without NuGet access.

Shipped tasks: `fix-failing-test`, `add-method-and-test` (acceptance via the `Verify` project, which the agent must not edit), `rename-symbol`.

## What a run does

1. Copies the fixture to a temp directory (build output skipped) and, with lessons enabled, copies `.ass/lessons` into `<workspace>/.ass/lessons`.
2. Runs `dotnet restore` once on the solution at the top of the workspace, so the agent's workspace opens with `obj/project.assets.json`
   present. The restore is inside the measured wall time (as it was before, as part of the first build).
3. Builds the production composition (`AddAss` from `Ass.Cli`) rooted at that directory, replacing only `IApprovalHandler` with an
   auto-approver: every approval is granted unless a path-like argument resolves outside the workspace (then it is rejected and counted).
   Shell commands are approved as-is, so run evals in a disposable environment.
4. Sets the task mode, runs the prompt headlessly, runs the success commands, repeats up to `maxTurns`.
5. Records: success, turns, tool calls, failed tool calls (`ERROR` results), rejected approvals, input/output tokens, cached input tokens (as reported by the endpoint), wall time, check exit codes.

`--without-lessons` renames the lessons directory (default: first `.ass/lessons` found upwards from the cwd) for the duration of the run
and restores it afterwards (also when the run throws; a hard kill can leave a `lessons.disabled-*` sibling).

## Output

`evals/results/<timestamp>-with|without-lessons.jsonl` (one JSON object per run, camelCase) and `.md` (summary table per task and total,
list of failed runs). The directory is git-ignored. Compare two runs (with/without lessons) by their Markdown tables.

## Tests

`tests/Ass.Evals.Tests` covers task loading, metrics aggregation, summary rendering, fixture copy, success checker, lessons switch,
option parsing, run scheduling (`--parallel`), fixture restore and the approval handler. No network.
