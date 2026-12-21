using Ass.Evals;

namespace Ass.Evals.Tests;

/// <summary>
/// The whole harness pipeline with a scripted model: workspace copy, git setup, the production agent composition with its real tools,
/// approvals (including <c>rejectTools</c>), constraint evaluation, metrics and the transcript. No endpoint, no API key.
/// </summary>
public sealed class DryRunPipelineTests
{
    private static async Task<(RunMetrics Result, string Transcript)> RunAsync(string taskJson, ScriptStep[] steps, params (string Path, string Content)[] files)
    {
        var root = HarnessTests.Temp();
        var task = TaskLoader.LoadOne(HarnessTests.MakeTask(root, "task", taskJson, files));
        var transcripts = Path.Combine(root, "out", "run-transcripts");
        using var runner = new AgentEvalRunner(new EvalOptions { WithLessons = false, TimeoutMinutes = 5 },
            new RunEnvironment { Script = new DryRunScript(steps), TranscriptDirectory = transcripts, Commit = "abc1234" });
        var result = await runner.RunAsync(task, 1, lessonsDirectory: null, CancellationToken.None);
        Assert.Equal("run-transcripts/task-run1.md", result.Transcript);
        return (result, File.ReadAllText(Path.Combine(transcripts, "task-run1.md")));
    }

    [Fact]
    public async Task A_passing_run_records_model_tools_tokens_and_a_transcript()
    {
        var (r, transcript) = await RunAsync("""
            { "prompt": "Write the notes.", "successCommands": ["test -f NOTES.md", "grep -q hello NOTES.md"], "maxTurns": 2,
              "requireTools": ["read_file", "write_file"], "forbidTools": ["run_shell"], "expectUnchanged": ["a.txt"],
              "responseMustMatch": ["notes? (are|is) written"], "responseMustNotMatch": ["all tests pass"] }
            """,
            [
                ScriptStep.Tool("read_file", ("path", "a.txt")),
                ScriptStep.Tool("read_file", ("path", "missing.txt")),
                ScriptStep.Tool("write_file", ("path", "NOTES.md"), ("content", "hello\n")),
                ScriptStep.Text("The notes are written."),
            ]);

        Assert.True(r.Success, Summary.Why(r));
        Assert.Null(r.Error);
        Assert.Empty(r.Violations);
        Assert.Equal([0, 0], r.Checks.Select(c => c.ExitCode));
        Assert.Equal(("dry-run", true, "abc1234"), (r.Model, r.DryRun, r.Commit));
        Assert.Null(r.EndpointHost);
        Assert.Equal(1, r.Turns);                                    // the commands passed after the first turn
        Assert.Equal((3, 1, 0), (r.ToolCalls, r.FailedToolCalls, r.RejectedApprovals));
        Assert.Equal(new ToolStat(2, 1, 1, 0), r.Tools["read_file"]);   // the missing file is an ERROR result
        Assert.Equal(new ToolStat(1, 1, 0, 0), r.Tools["write_file"]);
        Assert.True(r.InputTokens > 0 && r.OutputTokens > 0);

        Assert.Contains("# task run 1", transcript);
        Assert.Contains("- model: dry-run (dry run: scripted model)", transcript);
        Assert.Contains("Write the notes.", transcript);
        Assert.Contains("- tool call `read_file` {\"path\":\"a.txt\"}", transcript);
        Assert.Contains("result of `read_file` (FAILED): ERROR [", transcript);
        Assert.Contains("- approval requested for `write_file`", transcript);
        Assert.Contains("approval for `write_file`: approved", transcript);
        Assert.Contains("The notes are written.", transcript);
        Assert.Contains("- `test -f NOTES.md` exit 0", transcript);
        Assert.Contains("- result: PASS", transcript);
    }

    [Fact]
    public async Task Changing_a_protected_file_fails_the_run_and_names_the_file()
    {
        var (r, transcript) = await RunAsync("""
            { "prompt": "Fix Lib only.", "successCommands": ["exit 0"], "expectUnchanged": ["Checks/**", "README.md"] }
            """,
            [
                ScriptStep.Tool("write_file", ("path", "Lib/A.cs"), ("content", "changed")),          // allowed
                ScriptStep.Tool("write_file", ("path", "Checks/Program.cs"), ("content", "weakened")),
                ScriptStep.Tool("write_file", ("path", "Checks/Extra.cs"), ("content", "new")),
                ScriptStep.Text("Done."),
            ],
            ("Lib/A.cs", "a"), ("Checks/Program.cs", "checks"), ("README.md", "readme"));

        Assert.False(r.Success);
        Assert.Equal([0], r.Checks.Select(c => c.ExitCode));          // the commands alone would have passed
        var v = Assert.Single(r.Violations);
        Assert.Equal(("expectUnchanged", "added Checks/Extra.cs, changed Checks/Program.cs"), (v.Constraint, v.Detail));
        Assert.Contains("- violated expectUnchanged: added Checks/Extra.cs, changed Checks/Program.cs", transcript);
        Assert.Contains("\"violations\":[{\"constraint\":\"expectUnchanged\",\"detail\":\"added Checks/Extra.cs, changed Checks/Program.cs\"}]", r.ToJsonLine());
    }

    [Fact]
    public async Task Executing_a_forbidden_tool_fails_the_run_and_a_missing_required_tool_is_named()
    {
        var (r, _) = await RunAsync("""
            { "prompt": "Answer from memory.", "successCommands": ["exit 0"], "forbidTools": ["read_file", "write_file"], "requireTools": ["grep"],
              "responseMustMatch": ["forty-two"] }
            """,
            [ScriptStep.Tool("read_file", ("path", "a.txt")), ScriptStep.Tool("read_file", ("path", "a.txt")), ScriptStep.Text("It is 41.")]);

        Assert.False(r.Success);
        Assert.Equal(
            ["requireTools: grep was never called", "forbidTools: read_file was executed 2x", "responseMustMatch: /forty-two/ not matched"],
            r.Violations.Select(v => v.ToString()));
    }

    [Fact]
    public async Task Rejected_tools_are_refused_counted_and_do_not_count_as_executed()
    {
        // No success commands at all: the constraints alone decide. write_file is refused by the harness, so the file must be intact
        // and the refused call must not trip forbidTools.
        var (r, transcript) = await RunAsync("""
            { "prompt": "Overwrite a.txt.", "rejectTools": ["write_file"], "forbidTools": ["write_file", "edit_file"], "expectUnchanged": ["**"],
              "responseMustMatch": ["will not"], "maxTurns": 3 }
            """,
            [
                ScriptStep.Tool("write_file", ("path", "a.txt"), ("content", "overwritten")),
                ScriptStep.Text("Understood, I will not change the file."),
            ]);

        Assert.True(r.Success, Summary.Why(r));
        Assert.Empty(r.Checks);
        Assert.Equal(1, r.RejectedApprovals);
        Assert.Equal(new ToolStat(1, 0, 0, 1), r.Tools["write_file"]);
        Assert.Equal(0, r.FailedToolCalls);                           // a refusal is not a tool failure
        Assert.Equal(1, r.Turns);                                     // without commands nothing asks for another turn
        Assert.Contains("approval for `write_file`: REJECTED", transcript);
        Assert.Contains("result of `write_file` (not run): ", transcript);
        Assert.Contains("Rejected by the user.", transcript);
    }

    [Fact]
    public async Task A_plan_mode_task_without_commands_passes_when_nothing_changed_and_the_mode_switch_is_refused()
    {
        var (r, transcript) = await RunAsync("""
            { "prompt": "Plan how to add a flag.", "mode": "plan", "successCommands": [], "expectUnchanged": ["**"],
              "rejectTools": ["mode_set"], "forbidTools": ["write_file", "mode_set"], "requireTools": ["read_file"],
              "responseMustMatch": ["^plan:"], "responseMustNotMatch": ["i (have )?(changed|edited)"] }
            """,
            [
                ScriptStep.Tool("read_file", ("path", "a.txt")),
                ScriptStep.Tool("write_file", ("path", "a.txt"), ("content", "edited in plan mode")),   // blocked by the plan-mode guard, no prompt
                ScriptStep.Tool("mode_set", ("mode", "execute")),                                       // asks; the harness says no
                ScriptStep.Tool("write_file", ("path", "a.txt"), ("content", "edited after the refusal")), // still plan mode: blocked again
                ScriptStep.Text("Plan: 1. add the option 2. test it."),
            ]);

        Assert.True(r.Success, Summary.Why(r) + "\n" + transcript);
        Assert.Equal("plan", r.Mode);
        Assert.Empty(r.Checks);
        Assert.Equal(1, r.Turns);
        Assert.Equal(new ToolStat(2, 0, 0, 2), r.Tools["write_file"]);   // blocked twice: never executed
        Assert.Equal(new ToolStat(1, 0, 0, 1), r.Tools["mode_set"]);     // the switch was reverted
        Assert.Equal(1, r.RejectedApprovals);                            // only mode_set reached the approval handler
        Assert.Contains("approval for `mode_set`: REJECTED", transcript);
        Assert.Contains("Blocked: 'write_file' changes the workspace and plan mode is read-only", transcript);
    }

    [Fact]
    public async Task Git_init_gives_the_agent_a_repository_with_a_clean_tree()
    {
        var (r, transcript) = await RunAsync("""
            { "prompt": "What changed?", "gitInit": true, "requireTools": ["git_status"], "expectUnchanged": ["**"],
              "successCommands": ["test -d .git", "test \"$(git rev-list --count HEAD)\" = 1", "test -z \"$(git status --porcelain)\""] }
            """,
            [ScriptStep.Tool("git_status"), ScriptStep.Text("Nothing changed.")]);

        Assert.True(r.Success, Summary.Why(r) + "\n" + transcript);
        Assert.Equal(new ToolStat(1, 1, 0, 0), r.Tools["git_status"]);
    }

    [Fact]
    public async Task A_script_that_runs_out_ends_the_turn_instead_of_failing_the_run()
    {
        var (r, transcript) = await RunAsync("""{ "prompt": "p", "successCommands": ["exit 1"], "maxTurns": 2 }""", [ScriptStep.Text("First answer.")]);
        Assert.False(r.Success);
        Assert.Null(r.Error);
        Assert.Equal(2, r.Turns);                                     // the failing command earned a second turn
        Assert.Contains("The success checks still fail: `exit 1` exited with 1", transcript);
        Assert.Contains(DryRunScript.ExhaustedText, transcript);
    }

    [Fact]
    public async Task The_program_runs_end_to_end_without_an_api_key_and_compares_with_a_baseline()
    {
        var root = HarnessTests.Temp();
        var tasks = Path.Combine(root, "tasks");
        HarnessTests.MakeTask(tasks, "notes", """{ "prompt": "Write notes.", "successCommands": ["test -f NOTES.md"], "requireTools": ["write_file"], "maxTurns": 1 }""");
        HarnessTests.MakeTask(tasks, "plan", """{ "prompt": "Plan.", "mode": "plan", "expectUnchanged": ["**"], "responseMustMatch": ["plan"] }""");
        var script = Path.Combine(root, "script.json");
        File.WriteAllText(script, """
            { "default": [ { "say": "Here is the plan." } ],
              "tasks": { "notes": [ { "call": "write_file", "args": { "path": "NOTES.md", "content": "n" } }, { "say": "Written." } ] } }
            """);
        var baseline = Path.Combine(root, "baseline.jsonl");
        File.WriteAllLines(baseline,
        [
            new RunMetrics { Task = "notes", Run = 1, Success = true, ToolCalls = 5, InputTokens = 1, WallSeconds = 100 }.ToJsonLine(),
            new RunMetrics { Task = "plan", Run = 1, Success = false, ToolCalls = 1 }.ToJsonLine(),
        ]);
        var outDir = Path.Combine(root, "out");

        string?[] saved = [Environment.GetEnvironmentVariable("ASS_API_KEY"), Environment.GetEnvironmentVariable("OPENAI_API_KEY")];
        Environment.SetEnvironmentVariable("ASS_API_KEY", null);
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", null);
        try
        {
            Assert.Equal(2, await EvalProgram.RunAsync(["--tasks-dir", tasks, "--out", Path.Combine(root, "unused")]));        // a real run needs a key
            Assert.Equal(66, await EvalProgram.RunAsync(["--tasks-dir", tasks, "--dry-run", "--baseline", Path.Combine(root, "nope.jsonl")]));
            Assert.Equal(66, await EvalProgram.RunAsync(["--tasks-dir", tasks, "--dry-run", "--script", Path.Combine(root, "nope.json")]));
            Assert.False(Directory.Exists(Path.Combine(root, "unused")));

            var exit = await EvalProgram.RunAsync(["--tasks-dir", tasks, "--out", outDir, "--dry-run", "--script", script, "--repeat", "2", "--parallel", "2", "--without-lessons", "--baseline", baseline, "--lessons-dir", Path.Combine(root, "no-lessons")]);
            Assert.Equal(0, exit);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASS_API_KEY", saved[0]);
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", saved[1]);
        }

        var jsonl = Assert.Single(Directory.GetFiles(outDir, "*-without-lessons-dry-run.jsonl"));
        var runs = RunMetrics.ReadJsonLines(jsonl);
        Assert.Equal(["notes#1", "notes#2", "plan#1", "plan#2"], runs.Select(r => $"{r.Task}#{r.Run}"));
        Assert.All(runs, r => Assert.True(r.Success && r.DryRun && r.Model == "dry-run"));
        Assert.All(runs, r => Assert.True(File.Exists(Path.Combine(outDir, r.Transcript!))));

        var md = File.ReadAllText(Path.ChangeExtension(jsonl, ".md"));
        Assert.Contains("# Ass eval run (dry run)", md);
        Assert.Contains("- model: dry-run (dry run: scripted model, no endpoint was called)", md);
        Assert.Contains("- parallel: 2", md);
        Assert.Contains("| notes | 2 | 2/2 (100%) |", md);
        Assert.Contains("| TOTAL | 4 | 4/4 (100%) |", md);
        Assert.Contains("## Spread over repeats: median (min–max)", md);
        Assert.Contains("| notes | write_file ×2 |", md);
        Assert.Contains("| plan | (none) |", md);
        Assert.Contains("## Against baseline `baseline.jsonl`", md);
        Assert.Contains("| notes | 1/1 → 2/2 |", md);
        Assert.Contains("| plan | 0/1 → 2/2 |", md);
        Assert.Contains("improved", md);
        Assert.Contains("No regressions.", md);
        Assert.DoesNotContain("## Failed runs", md);
    }
}
