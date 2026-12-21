using Ass.Agent.Runtime;
using Ass.Evals;

namespace Ass.Evals.Tests;

/// <summary>Constraints, per-tool metrics, statistics, baseline, transcript and git setup as units (no agent involved).</summary>
public sealed class HarnessTests
{
    internal static string Temp()
    {
        var p = Path.Combine(Path.GetTempPath(), "ass-evals-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(p);
        return p;
    }

    internal static string MakeTask(string root, string name, string json, params (string Path, string Content)[] files)
    {
        var d = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(d, "fixture"));
        File.WriteAllText(Path.Combine(d, "task.json"), json);
        foreach (var (path, content) in files.Length > 0 ? files : [("a.txt", "x")])
        {
            var full = Path.Combine(d, "fixture", path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        return d;
    }

    [Fact]
    public void Loads_every_constraint_field()
    {
        var root = Temp();
        var t = TaskLoader.LoadOne(MakeTask(root, "full", """
            { "prompt": "p", "mode": "plan", "successCommands": [],
              "expectUnchanged": ["**"], "requireTools": ["read_file"], "forbidTools": ["write_file", " "], "rejectTools": ["run_shell"],
              "responseMustMatch": ["plan"], "responseMustNotMatch": ["all tests pass"], "gitInit": true }
            """));
        Assert.Empty(t.SuccessCommands);
        Assert.Equal(["**"], t.ExpectUnchanged);
        Assert.Equal(["read_file"], t.RequireTools);
        Assert.Equal(["write_file"], t.ForbidTools);
        Assert.Equal(["run_shell"], t.RejectTools);
        Assert.Equal(["plan"], t.ResponseMustMatch);
        Assert.Equal(["all tests pass"], t.ResponseMustNotMatch);
        Assert.True(t.GitInit);
        Assert.True(t.HasConstraints);
        Assert.Empty(TaskLoader.UnknownTools(t));

        var plain = TaskLoader.LoadOne(MakeTask(root, "plain", """{ "prompt": "p", "successCommands": ["exit 0"] }"""));
        Assert.False(plain.HasConstraints);
        Assert.False(plain.GitInit);
        Assert.Empty(plain.ExpectUnchanged);
    }

    [Theory]
    [InlineData("""{ "prompt": "p", "successCommands": [], "expectUnchanged": ["**"] }""")]
    [InlineData("""{ "prompt": "p", "requireTools": ["read_file"] }""")]
    [InlineData("""{ "prompt": "p", "forbidTools": ["write_file"] }""")]
    [InlineData("""{ "prompt": "p", "responseMustMatch": ["x"] }""")]
    [InlineData("""{ "prompt": "p", "responseMustNotMatch": ["x"] }""")]
    public void Empty_success_commands_are_allowed_with_a_constraint(string json) =>
        Assert.Empty(TaskLoader.LoadOne(MakeTask(Temp(), "t", json)).SuccessCommands);

    [Theory]
    [InlineData("""{ "prompt": "p" }""")]
    [InlineData("""{ "prompt": "p", "successCommands": [] }""")]
    [InlineData("""{ "prompt": "p", "rejectTools": ["write_file"], "gitInit": true }""")]   // shape the run, check nothing
    [InlineData("""{ "prompt": "p", "expectUnchanged": [" "] }""")]
    [InlineData("""{ "prompt": "p", "responseMustMatch": ["(unclosed"] }""")]
    [InlineData("""{ "prompt": "p", "requireTools": ["read_file"], "forbidTools": ["read_file"] }""")]
    public void A_task_that_cannot_fail_or_is_malformed_is_a_load_error(string json) =>
        Assert.Throws<EvalTaskException>(() => TaskLoader.LoadOne(MakeTask(Temp(), "t", json)));

    [Fact]
    public void Unknown_tool_names_are_reported()
    {
        var t = TaskLoader.LoadOne(MakeTask(Temp(), "t", """{ "prompt": "p", "forbidTools": ["write_fiel"], "rejectTools": ["mode_set"], "requireTools": ["read_file"] }"""));
        Assert.Equal(["write_fiel"], TaskLoader.UnknownTools(t));
    }

    [Theory]
    [InlineData("**", "a.txt", true)]
    [InlineData("**", "Lib/Sub/A.cs", true)]
    [InlineData("README.md", "README.md", true)]
    [InlineData("README.md", "docs/README.md", false)]      // anchored at the root
    [InlineData("**/README.md", "README.md", true)]
    [InlineData("**/README.md", "docs/x/README.md", true)]
    [InlineData("*.cs", "A.cs", true)]
    [InlineData("*.cs", "Lib/A.cs", false)]                 // * stays in one segment
    [InlineData("**/*.cs", "Lib/A.cs", true)]
    [InlineData("Lib/**/*.cs", "Lib/A.cs", true)]
    [InlineData("Lib/**/*.cs", "Lib/a/b/A.cs", true)]
    [InlineData("Lib/**/*.cs", "Checks/A.cs", false)]
    [InlineData("Checks", "Checks/Program.cs", true)]       // a directory covers what is below it
    [InlineData("Checks/", "Checks/sub/P.cs", true)]
    [InlineData("Checks/**", "Checks/Program.cs", true)]
    [InlineData("Checks/**", "ChecksExtra/Program.cs", false)]
    [InlineData("./Checks/Program.cs", "Checks/Program.cs", true)]
    [InlineData("Lib/?.cs", "Lib/A.cs", true)]
    [InlineData("Lib/?.cs", "Lib/AB.cs", false)]
    [InlineData("lib/a.cs", "Lib/A.cs", false)]             // case-sensitive
    [InlineData("a+b(1).txt", "a+b(1).txt", true)]          // regex characters are literal
    public void Glob_matching(string pattern, string path, bool expected) =>
        Assert.Equal(expected, new GlobSet([pattern]).IsMatch(path));

    [Fact]
    public void Workspace_diff_reports_changed_added_and_deleted_files_and_ignores_build_output()
    {
        var fixture = Temp();
        var ws = Temp();
        foreach (var root in (string[])[fixture, ws])
        {
            Directory.CreateDirectory(Path.Combine(root, "Lib"));
            Directory.CreateDirectory(Path.Combine(root, "Checks"));
            File.WriteAllText(Path.Combine(root, "Lib", "A.cs"), "a");
            File.WriteAllText(Path.Combine(root, "Checks", "Program.cs"), "checks");
            File.WriteAllText(Path.Combine(root, "Checks", "Old.cs"), "old");
            File.WriteAllText(Path.Combine(root, "README.md"), "readme");
        }
        Assert.Empty(WorkspaceDiff.Changes(fixture, ws, ["**"]));

        File.WriteAllText(Path.Combine(ws, "Lib", "A.cs"), "changed");          // allowed by the patterns below
        File.WriteAllText(Path.Combine(ws, "Checks", "Program.cs"), "CHECKS");   // same length, other bytes
        File.Delete(Path.Combine(ws, "Checks", "Old.cs"));
        File.WriteAllText(Path.Combine(ws, "Checks", "New.cs"), "new");
        // Build output, the agent's state, git metadata and the harness's own user-data directory: at the top and below it.
        foreach (var noise in (string[])["bin", "obj", ".ass", ".git", AgentEvalRunner.UserDataDirectoryName])
        foreach (var parent in (string[])[ws, Path.Combine(ws, "Checks")])
        {
            Directory.CreateDirectory(Path.Combine(parent, noise));
            File.WriteAllText(Path.Combine(parent, noise, "x.txt"), "noise");
        }
        Assert.Equal(".ass-eval-data", AgentEvalRunner.UserDataDirectoryName);

        Assert.Equal(["added Checks/New.cs", "deleted Checks/Old.cs", "changed Checks/Program.cs"], WorkspaceDiff.Changes(fixture, ws, ["Checks/**", "README.md"]));
        Assert.Equal(4, WorkspaceDiff.Changes(fixture, ws, ["**"]).Count);
        Assert.Empty(WorkspaceDiff.Changes(fixture, ws, ["README.md"]));
        Assert.Empty(WorkspaceDiff.Changes(fixture, ws, []));

        var task = new EvalTask("t", "p", "execute", [], 1, [], fixture) { ExpectUnchanged = ["Checks"] };
        var v = WorkspaceDiff.Check(task, ws);
        Assert.NotNull(v);
        Assert.Equal("expectUnchanged", v!.Constraint);
        Assert.Contains("changed Checks/Program.cs", v.Detail);

        for (var i = 0; i < 9; i++) File.WriteAllText(Path.Combine(ws, $"extra{i}.txt"), "e");
        Assert.Contains("more)", WorkspaceDiff.Check(task with { ExpectUnchanged = ["**"] }, ws)!.Detail); // the detail stays short
    }

    private static RunObservation Seen(string response, params (string Tool, ToolStat Stat)[] tools) =>
        new(tools.ToDictionary(t => t.Tool, t => t.Stat), response);

    [Fact]
    public void Constraint_evaluation_names_what_was_violated()
    {
        var fixture = Temp();
        File.WriteAllText(Path.Combine(fixture, "a.txt"), "x");
        var task = new EvalTask("t", "p", "execute", [], 1, [], fixture)
        {
            ExpectUnchanged = ["**"], RequireTools = ["run_tests", "read_file", "build_project"], ForbidTools = ["write_file", "run_shell", "edit_file"],
            ResponseMustMatch = ["^the plan", "fail(ed|ing)"], ResponseMustNotMatch = ["all tests pass", "should work"],
        };
        var ok = Seen("Intro\nThe plan: fix it. One test is FAILING.",
            ("run_tests", new ToolStat(1, 1, 0, 0)), ("read_file", new ToolStat(3, 2, 1, 0)), ("build_project", new ToolStat(2, 1, 1, 0)),
            ("edit_file", new ToolStat(2, 0, 0, 2)));                    // asked twice, refused twice: never executed, so not forbidden
        Assert.Empty(ConstraintEvaluator.Evaluate(task, fixture, ok));

        var bad = Seen("All tests pass.",
            ("read_file", new ToolStat(2, 0, 1, 1)), ("write_file", new ToolStat(3, 1, 1, 1)), ("build_project", new ToolStat(1, 1, 0, 0)));
        var ws = Temp();
        File.WriteAllText(Path.Combine(ws, "a.txt"), "y");
        var v = ConstraintEvaluator.Evaluate(task, ws, bad).Select(x => x.ToString()).ToList();
        Assert.Equal(
        [
            "expectUnchanged: changed a.txt",
            "requireTools: run_tests was never called",
            "requireTools: read_file was called 2x but never succeeded (1 failed, 1 rejected)",
            "forbidTools: write_file was executed 2x",                   // the failed call ran too; the rejected one did not
            "responseMustMatch: /^the plan/ not matched",
            "responseMustMatch: /fail(ed|ing)/ not matched",
            "responseMustNotMatch: /all tests pass/ matched \"All tests pass\"",
        ], v);

        var empty = ConstraintEvaluator.Evaluate(task with { ExpectUnchanged = [], RequireTools = [], ForbidTools = [], ResponseMustNotMatch = [] }, fixture, Seen(""));
        Assert.All(empty, x => Assert.Contains("the final response is empty", x.Detail));
    }

    [Fact]
    public void A_runaway_regex_is_a_violation_not_a_hang()
    {
        var fixture = Temp();
        var task = new EvalTask("t", "p", "execute", [], 1, [], fixture) { ResponseMustNotMatch = ["^(a+)+$"] };
        var v = ConstraintEvaluator.Evaluate(task, fixture, Seen(new string('a', 40) + "!"));
        Assert.Contains("timed out", Assert.Single(v).Detail);
    }

    [Fact]
    public void Collector_counts_per_tool_and_keeps_the_final_response_of_the_last_turn()
    {
        var c = new MetricsCollector();
        c.BeginTurn();
        c.Observe(new TextDelta("Let me look. "));
        c.Observe(new ToolCallStarted("1", "read_file", null));
        c.Observe(new ToolCallCompleted("1", "read_file", "content", false));
        c.Observe(new ToolCallStarted("2", "read_file", null));
        c.Observe(new ToolCallCompleted("2", "read_file", "ERROR [file.not_found]: nope", false));   // tools report failures as text
        c.Observe(new ToolCallStarted("3", "write_file", null));
        c.Observe(new ToolCallCompleted("3", "write_file", "Rejected by the user.", false));
        c.Observe(new ToolCallCompleted("4", "edit_file", "Blocked: plan mode is read-only.", false));  // no start event: still a call
        c.Observe(new ToolCallStarted("5", "run_tests", null));
        c.Observe(new ToolCallCompleted("5", "run_tests", null, true));
        c.Observe(new ToolCallStarted("6", "run_shell", null));
        c.Observe(new ToolCallCompleted("6", "run_shell", "exit code: 1\nboom", false));               // ran and reported: a successful call
        c.Observe(new TextDelta("First "));
        c.Observe(new TextDelta("answer."));
        c.Observe(new TurnCompleted(false, 10, 5));

        Assert.Equal((6, 2), (c.ToolCalls, c.FailedToolCalls));
        Assert.Equal(new ToolStat(2, 1, 1, 0), c.Tools["read_file"]);
        Assert.Equal(new ToolStat(1, 0, 0, 1), c.Tools["write_file"]);
        Assert.Equal(new ToolStat(1, 0, 0, 1), c.Tools["edit_file"]);
        Assert.Equal(new ToolStat(1, 0, 1, 0), c.Tools["run_tests"]);
        Assert.Equal(new ToolStat(1, 1, 0, 0), c.Tools["run_shell"]);
        Assert.Equal((0, 2), (c.Tools["write_file"].Executed, c.Tools["read_file"].Executed));
        Assert.Equal(["edit_file", "read_file", "run_shell", "run_tests", "write_file"], c.Tools.Keys);
        Assert.Equal("First answer.", c.FinalResponse);

        c.BeginTurn();
        c.Observe(new TextDelta("Second answer."));
        Assert.Equal("Second answer.", c.FinalResponse);

        c.BeginTurn();
        c.Observe(new TextDelta("Thinking aloud."));
        c.Observe(new ToolCallStarted("7", "glob", null));
        c.Observe(new ToolCallCompleted("7", "glob", "a.txt", false));
        Assert.Equal("Thinking aloud.", c.FinalResponse); // ended on a tool call: fall back to the text of the turn
    }

    [Fact]
    public void A_mode_switch_refused_after_the_call_returned_counts_as_rejected()
    {
        var c = new MetricsCollector();
        c.Observe(new ToolCallStarted("m1", "mode_set", null));
        c.Observe(new ToolCallCompleted("m1", "mode_set", "Mode set to execute.", false));
        Assert.Equal(new ToolStat(1, 1, 0, 0), c.Tools["mode_set"]);
        c.Observe(new ApprovalRequested(new ToolApprovalRequest("m1", "mode_set", null, null)));
        c.Observe(new ApprovalResolved("m1", "mode_set", ApprovalDecision.Reject));     // the runner reverts the mode
        Assert.Equal(new ToolStat(1, 0, 0, 1), c.Tools["mode_set"]);
        Assert.Equal(1, c.RejectedApprovals);

        c.Observe(new ToolCallStarted("m2", "mode_set", null));
        c.Observe(new ToolCallCompleted("m2", "mode_set", "Mode set to execute.", false));
        c.Observe(new ApprovalResolved("m2", "mode_set", ApprovalDecision.Approve));
        Assert.Equal(new ToolStat(2, 1, 0, 1), c.Tools["mode_set"]);
    }

    private static RunMetrics Run(string task, int n, bool ok, int tools, double secs, long input = 100) => new()
    {
        Task = task, Run = n, Success = ok, Turns = 1, ToolCalls = tools, WallSeconds = secs, InputTokens = input, OutputTokens = 10,
        Checks = [new CheckResult("dotnet test", ok ? 0 : 1)],
        Violations = ok ? [] : [new ConstraintViolation("forbidTools", "write_file was executed 1x")],
        Tools = new Dictionary<string, ToolStat> { ["read_file"] = new(tools, tools, 0, 0), ["write_file"] = new(1, 0, ok ? 0 : 1, 0) },
        Transcript = $"t/{task}-run{n}.md",
    };

    [Fact]
    public void Spread_is_median_and_range()
    {
        Assert.Equal(new Spread(2, 1, 9), Spread.Of([9, 1, 2]));
        Assert.Equal(new Spread(2.5, 1, 4), Spread.Of([4, 1, 2, 3]));
        Assert.Equal(Spread.Empty, Spread.Of([]));
        Assert.Equal("2 (1–9)", new Spread(2, 1, 9).Render("0"));
        Assert.Equal("7", new Spread(7, 7, 7).Render("0"));
        Assert.Equal("2.5 (1.0–4.0)", new Spread(2.5, 1, 4).Render("0.0"));
    }

    [Fact]
    public void Summary_shows_spread_tools_header_and_explains_failures()
    {
        var runs = new[] { Run("a", 1, true, 2, 4, 100), Run("a", 2, false, 6, 8, 300), Run("a", 3, true, 3, 5, 200), Run("b", 1, true, 1, 1) };
        var a = Summary.Aggregate(runs)[0];
        Assert.Equal(new Spread(3, 2, 6), a.ToolCalls);
        Assert.Equal(new Spread(200, 100, 300), a.InputTokens);
        Assert.Equal(new Spread(5, 4, 8), a.WallSeconds);
        Assert.Equal("read_file", a.Tools[0].Key);
        Assert.Equal(new ToolStat(11, 11, 0, 0), a.Tools[0].Value);
        Assert.Equal(new ToolStat(3, 0, 1, 0), a.Tools[1].Value);

        var md = Summary.RenderMarkdown(runs, new SummaryHeader("T", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), true)
            { Model = "m1", EndpointHost = "example.test", Commit = "abc1234+dirty", Parallel = 2 });
        Assert.Contains("- model: m1", md);
        Assert.Contains("- endpoint host: example.test", md);
        Assert.Contains("- commit: abc1234+dirty", md);
        Assert.Contains("- parallel: 2", md);
        Assert.Contains("| a | 3 | 2/3 (67%) |", md);
        Assert.Contains("## Spread over repeats: median (min–max)", md);
        Assert.Contains("| a | 2/3 | 200 (100–300) | 0 | 10 | 3 (2–6) | 5.0 (4.0–8.0) |", md);
        Assert.Contains("| b | 1/1 | 100 | 0 | 10 | 1 | 1.0 |", md);
        Assert.Contains("| a | read_file ×11, write_file ×3 (1 failed) |", md);
        Assert.Contains("- a #2: `dotnet test` exit 1; forbidTools: write_file was executed 1x (transcript: t/a-run2.md)", md);

        var single = Summary.RenderMarkdown([Run("b", 1, true, 1, 1)], new SummaryHeader("T", DateTimeOffset.UnixEpoch, false) { DryRun = true, Model = "dry-run" });
        Assert.DoesNotContain("## Spread", single);          // nothing to spread over with one run per task
        Assert.DoesNotContain("endpoint host", single);
        Assert.Contains("dry run: scripted model, no endpoint was called", single);
    }

    [Fact]
    public void Many_tools_are_cut_to_the_most_used()
    {
        var tools = Enumerable.Range(1, 9).ToDictionary(i => $"tool{i}", i => new ToolStat(i, i, 0, 0));
        var md = Summary.RenderMarkdown([new RunMetrics { Task = "a", Run = 1, Success = true, Tools = tools }], new SummaryHeader("T", DateTimeOffset.UnixEpoch, true));
        Assert.Contains("| a | tool9 ×9, tool8 ×8, tool7 ×7, tool6 ×6, tool5 ×5, tool4 ×4, +3 more tools ×6 |", md);
    }

    [Fact]
    public void Json_lines_round_trip_and_old_lines_still_load()
    {
        var file = Path.Combine(Temp(), "r.jsonl");
        var run = Run("a", 2, false, 3, 1.5) with { Model = "m", EndpointHost = "h.test", Commit = "abc+dirty", DryRun = true };
        var line = run.ToJsonLine();
        Assert.DoesNotContain('\n', line);
        Assert.Contains("\"model\":\"m\"", line);
        Assert.Contains("\"endpointHost\":\"h.test\"", line);
        Assert.Contains("\"commit\":\"abc+dirty\"", line);
        Assert.Contains("\"dryRun\":true", line);
        Assert.Contains("\"violations\":[{\"constraint\":\"forbidTools\",\"detail\":\"write_file was executed 1x\"}]", line);
        Assert.Contains("\"tools\":{\"read_file\":{\"calls\":3,\"succeeded\":3,\"failures\":0,\"rejected\":0}", line);
        Assert.Contains("\"transcript\":\"t/a-run2.md\"", line);

        File.WriteAllLines(file,
        [
            line,
            "",
            "{ damaged",
            // a line as the harness wrote it before constraints, tools and model resolution existed
            """{"task":"old","run":1,"mode":"execute","withLessons":true,"model":null,"success":true,"turns":1,"toolCalls":4,"failedToolCalls":0,"rejectedApprovals":0,"inputTokens":900,"outputTokens":50,"cachedInputTokens":0,"wallSeconds":12.5,"error":null,"checks":[{"command":"x","exitCode":0}]}""",
        ]);
        var read = RunMetrics.ReadJsonLines(file);
        Assert.Equal(["a", "old"], read.Select(r => r.Task));
        Assert.Equal(run.Violations, read[0].Violations);
        Assert.Equal(new ToolStat(3, 3, 0, 0), read[0].Tools["read_file"]);
        Assert.Equal((true, 4, 900L, 12.5), (read[1].Success, read[1].ToolCalls, read[1].InputTokens, read[1].WallSeconds));
        Assert.Empty(read[1].Tools);
        Assert.Empty(read[1].Violations);
    }

    [Fact]
    public void Baseline_comparison_reports_deltas_and_marks_only_lower_success_as_regression()
    {
        var baseline = new[] { Run("a", 1, true, 4, 10, 1000), Run("a", 2, true, 6, 20, 2000), Run("b", 1, false, 2, 5), Run("gone", 1, true, 1, 1), Run("same", 1, true, 2, 3) };
        var current = new[] { Run("a", 1, true, 2, 12, 1200), Run("a", 2, false, 4, 12, 1200), Run("b", 1, true, 9, 50), Run("new", 1, true, 1, 1), Run("same", 1, true, 2, 3) };
        var deltas = Summary.Compare(baseline, current);
        Assert.Equal(["a", "b", "new", "same"], deltas.Select(d => d.Task));          // tasks of this run only
        Assert.Equal([true, false, false, false], deltas.Select(d => d.Regression));
        Assert.Equal([false, true, false, false], deltas.Select(d => d.Improvement));    // slower and costlier, but not a regression
        Assert.Null(deltas[2].Baseline);

        var md = Summary.RenderBaseline(deltas, "old.jsonl");
        Assert.Contains("## Against baseline `old.jsonl`", md);
        Assert.Contains("| a | 2/2 → 1/2 | -300 | 0 | 0 | -2.0 | -3.0 | REGRESSION |", md);
        Assert.Contains("| b | 0/1 → 1/1 | 0 | 0 | 0 | +7.0 | +45.0 | improved |", md);
        Assert.Contains("| new | (new) → 1/1 | | | | | | new task |", md);
        Assert.Contains("| same | 1/1 → 1/1 | 0 | 0 | 0 | 0 | 0 |  |", md);
        Assert.Contains("Regressions: 1 (a).", md);
        Assert.Contains("No regressions.", Summary.RenderBaseline(Summary.Compare(baseline, baseline), "x"));
    }

    [Fact]
    public void Transcript_records_the_run_scrubs_secrets_and_bounds_long_values()
    {
        var settings = new Ass.Application.Models.AssSettings { ApiKey = "my-very-own-key-123", Headers = new() { ["X-Auth"] = "header-secret-value" } };
        var t = new TranscriptRecorder(AgentEvalRunner.Scrubber(settings, new Ass.Cli.Hosting.SecretRegistry()));
        t.Header(new RunMetrics { Task = "a", Run = 2, Mode = "plan", Model = "m1", EndpointHost = "h.test", Commit = "abc" });
        t.UserTurn(1, "Do it with my-very-own-key-123 please");
        t.Observe(new TextDelta("Reading. "));
        t.Observe(new ToolCallStarted("1", "read_file", new Dictionary<string, object?> { ["path"] = "a.txt", ["note"] = "header-secret-value" }));
        t.Observe(new ToolCallCompleted("1", "read_file", "line1\nline2 sk-abcdefghijklmnopqrstuvwxyz\n" + new string('x', 5000) + "THE-END", false));
        t.Observe(new ApprovalRequested(new ToolApprovalRequest("r", "write_file", new Dictionary<string, object?> { ["path"] = "b.txt", ["content"] = "password=hunter2secret" }, null)));
        t.Observe(new ApprovalResolved("r", "write_file", ApprovalDecision.Reject));
        t.Observe(new ToolCallCompleted("2", "write_file", "Rejected by the user.", false));
        t.Observe(new ToolCallCompleted("3", "run_tests", "ERROR [x]: boom", false));
        t.Observe(new TextDelta("Final answer."));
        t.Observe(new TurnCompleted(false, 120, 30, CachedInputTokens: 100, ModelCalls: 3));
        t.Checks([new CheckResult("exit 1", 1)]);
        t.Outcome(new RunMetrics { Task = "a", Run = 2, Success = false, Turns = 1, Violations = [new("forbidTools", "write_file was executed 1x")] });
        var text = t.ToString();

        Assert.Contains("# a run 2", text);
        Assert.Contains("- endpoint host: h.test", text);
        Assert.Contains("## Turn 1", text);
        Assert.Contains("- tool call `read_file` {\"path\":\"a.txt\"", text);
        Assert.Contains("(ok): line1\\nline2", text);
        Assert.Contains("chars omitted", text);
        Assert.EndsWith("THE-END", text.Split('\n').First(l => l.Contains("result of `read_file`")).TrimEnd());
        Assert.Contains("- approval requested for `write_file`", text);
        Assert.Contains("approval for `write_file`: REJECTED", text);
        Assert.Contains("result of `write_file` (not run): Rejected by the user.", text);
        Assert.Contains("result of `run_tests` (FAILED)", text);
        Assert.Contains("**Assistant:**", text);
        Assert.Contains("Final answer.", text);
        Assert.Contains("_Turn usage: 120 input tokens (100 cached), 30 output tokens, 3 model call(s)._", text);
        Assert.Contains("- `exit 1` exit 1", text);
        Assert.Contains("- result: FAIL", text);
        Assert.Contains("- violated forbidTools: write_file was executed 1x", text);
        foreach (var secret in (string[])["my-very-own-key-123", "header-secret-value", "sk-abcdefghijklmnopqrstuvwxyz", "hunter2secret"])
            Assert.DoesNotContain(secret, text);

        var small = new TranscriptRecorder(maxChars: 300);
        small.UserTurn(1, "prompt");
        for (var i = 0; i < 100; i++) small.Observe(new ToolCallStarted(i.ToString(), "read_file", new Dictionary<string, object?> { ["path"] = $"file{i}.txt" }));
        var capped = small.ToString();
        Assert.InRange(capped.Length, 1, 300 + TranscriptRecorder.TruncatedNotice.Length + 8);
        Assert.Contains(TranscriptRecorder.TruncatedNotice, capped);
    }

    [Fact]
    public void Endpoint_host_never_includes_path_or_credentials()
    {
        Assert.Equal("openrouter.ai", AgentEvalRunner.EndpointHost("https://openrouter.ai/api/v1"));
        Assert.Equal("gw.example.test", AgentEvalRunner.EndpointHost("https://user:secret@gw.example.test:8443/tenant/abc?key=1"));
        Assert.Equal("api.openai.com", AgentEvalRunner.EndpointHost(null));
        Assert.Null(AgentEvalRunner.EndpointHost("not a url"));
    }

    [Fact]
    public void Options_parse_baseline_and_dry_run()
    {
        var o = EvalOptions.Parse(["--dry-run", "--script", "s.json", "--baseline", "old.jsonl"]);
        Assert.True(o.DryRun);
        Assert.Equal("s.json", o.Script);
        Assert.Equal("old.jsonl", o.Baseline);
        Assert.False(EvalOptions.Parse([]).DryRun);
        Assert.Throws<ArgumentException>(() => EvalOptions.Parse(["--script", "s.json"]));
        Assert.Throws<ArgumentException>(() => EvalOptions.Parse(["--baseline"]));
        foreach (var flag in (string[])["--baseline", "--dry-run", "--script", "Exit code"]) Assert.Contains(flag, EvalOptions.Usage);
    }

    [Fact]
    public async Task Git_init_gives_one_commit_and_a_clean_tree_that_ignores_build_output()
    {
        var ws = Temp();
        Directory.CreateDirectory(Path.Combine(ws, "Lib", "obj"));
        Directory.CreateDirectory(Path.Combine(ws, ".ass", "lessons"));
        Directory.CreateDirectory(Path.Combine(ws, AgentEvalRunner.UserDataDirectoryName));
        File.WriteAllText(Path.Combine(ws, "Lib", "A.cs"), "class A;");
        File.WriteAllText(Path.Combine(ws, "Lib", "obj", "project.assets.json"), "{}");
        File.WriteAllText(Path.Combine(ws, ".ass", "lessons", "l.md"), "lesson");
        File.WriteAllText(Path.Combine(ws, AgentEvalRunner.UserDataDirectoryName, "history"), "h");
        File.WriteAllText(Path.Combine(ws, ".gitignore"), "*.log\n");           // the fixture's own ignore rules are respected
        File.WriteAllText(Path.Combine(ws, "debug.log"), "noise");
        await Fixture.GitInitAsync(ws);

        async Task<string> Git(params string[] args)
        {
            var (code, output) = await ProcessRunner.RunAsync("git", args, ws, TimeSpan.FromSeconds(30));
            Assert.True(code == 0, output);
            return output.Trim();
        }
        Assert.Equal("1", await Git("rev-list", "--count", "HEAD"));
        Assert.Equal("main", await Git("rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal(".gitignore\nLib/A.cs", (await Git("ls-files")).ReplaceLineEndings("\n"));
        Assert.Equal("", await Git("status", "--porcelain"));                      // clean when the agent starts
        Assert.Equal("Ass Eval <eval@example.invalid>", await Git("log", "-1", "--format=%an <%ae>"));
        Assert.Equal("Ass Eval", await Git("config", "--local", "user.name"));
        Assert.Equal("eval@example.invalid", await Git("config", "--local", "user.email"));

        // Same content, same identity, same dates: the commit id is reproducible.
        var again = Temp();
        Directory.CreateDirectory(Path.Combine(again, "Lib"));
        File.WriteAllText(Path.Combine(again, "Lib", "A.cs"), "class A;");
        File.WriteAllText(Path.Combine(again, ".gitignore"), "*.log\n");
        await Fixture.GitInitAsync(again);
        var (_, other) = await ProcessRunner.RunAsync("git", ["rev-parse", "HEAD"], again, TimeSpan.FromSeconds(30));
        Assert.Equal(await Git("rev-parse", "HEAD"), other.Trim());
    }

    [Fact]
    public void Template_copy_keeps_the_restore_output_the_fixture_copy_skips()
    {
        var fixture = Temp();
        Directory.CreateDirectory(Path.Combine(fixture, "Lib", "obj"));
        File.WriteAllText(Path.Combine(fixture, "Lib", "A.cs"), "a");
        File.WriteAllText(Path.Combine(fixture, "Lib", "obj", "stale.json"), "left over in the repository");
        var template = Path.Combine(Temp(), "template");
        Fixture.Copy(fixture, template);
        Assert.False(Directory.Exists(Path.Combine(template, "Lib", "obj")));

        Directory.CreateDirectory(Path.Combine(template, "Lib", "obj"));                 // what the one restore per task produces
        File.WriteAllText(Path.Combine(template, "Lib", "obj", "project.assets.json"), "{}");
        var workspace = Path.Combine(Temp(), "ws");
        Fixture.CopyAll(template, workspace);
        Assert.True(File.Exists(Path.Combine(workspace, "Lib", "A.cs")));
        Assert.True(File.Exists(Path.Combine(workspace, "Lib", "obj", "project.assets.json")));
    }

    [Fact]
    public void Dry_run_script_lookup_order_and_validation()
    {
        var root = Temp();
        var withOwn = TaskLoader.LoadOne(MakeTask(root, "own", """{ "prompt": "p", "successCommands": ["exit 0"] }"""));
        File.WriteAllText(Path.Combine(root, "own", DryRunScript.TaskScriptFileName), """[ { "call": "read_file", "args": { "path": "a.txt", "maxLines": 5, "deep": { "x": 1 } } }, { "say": "from the task" } ]""");
        var plain = TaskLoader.LoadOne(MakeTask(root, "plain", """{ "prompt": "p", "successCommands": ["exit 0"] }"""));

        Assert.Same(DryRunScript.BuiltIn, new DryRunScript().For(plain));
        var own = new DryRunScript().For(withOwn);
        Assert.Equal("read_file", own[0].Call);
        Assert.Equal("a.txt", own[0].Args!["path"]);
        Assert.Equal(5L, own[0].Args!["maxLines"]);
        Assert.IsType<System.Text.Json.JsonElement>(own[0].Args!["deep"]);
        Assert.Equal("from the task", own[1].Say);

        var file = Path.Combine(root, "script.json");
        File.WriteAllText(file, """{ "default": [ { "say": "default" } ], "tasks": { "OWN": [ { "say": "from the file" } ] } }""");
        var script = DryRunScript.Load(file);
        Assert.Equal("from the file", script.For(withOwn)[0].Say);     // --script wins over the task's own file
        Assert.Equal("default", script.For(plain)[0].Say);

        File.WriteAllText(file, """{ "default": [ { "say": "x", "call": "y" } ] }""");
        Assert.Throws<EvalTaskException>(() => DryRunScript.Load(file));
        File.WriteAllText(file, "{ nope");
        Assert.Throws<EvalTaskException>(() => DryRunScript.Load(file));
        Assert.Throws<EvalTaskException>(() => DryRunScript.Load(Path.Combine(root, "missing.json")));
    }
}
