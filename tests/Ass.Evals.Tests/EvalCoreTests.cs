using Ass.Agent.Runtime;
using Ass.Domain.Common;
using Ass.Evals;

namespace Ass.Evals.Tests;

public sealed class EvalCoreTests
{
    private static string Temp()
    {
        var p = Path.Combine(Path.GetTempPath(), "ass-evals-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(p);
        return p;
    }

    private static string MakeTask(string root, string name, string json, bool fixture = true)
    {
        var d = Path.Combine(root, name);
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "task.json"), json);
        if (fixture) { Directory.CreateDirectory(Path.Combine(d, "fixture")); File.WriteAllText(Path.Combine(d, "fixture", "a.txt"), "x"); }
        return d;
    }

    [Fact]
    public void Loads_task_with_defaults_and_validates()
    {
        var root = Temp();
        var d = MakeTask(root, "t1", """{ "prompt": "do it", "successCommands": ["exit 0"], "tags": ["a"] }""");
        var t = TaskLoader.LoadOne(d);
        Assert.Equal("t1", t.Name);
        Assert.Equal("execute", t.Mode);
        Assert.Equal(TaskLoader.DefaultMaxTurns, t.MaxTurns);
        Assert.True(t.HasTag("A"));

        Assert.Throws<EvalTaskException>(() => TaskLoader.LoadOne(MakeTask(root, "bad1", """{ "prompt": "", "successCommands": ["x"] }""")));
        Assert.Throws<EvalTaskException>(() => TaskLoader.LoadOne(MakeTask(root, "bad2", """{ "prompt": "p", "mode": "yolo", "successCommands": ["x"] }""")));
        Assert.Throws<EvalTaskException>(() => TaskLoader.LoadOne(MakeTask(root, "bad3", """{ "prompt": "p", "successCommands": [] }""")));
        Assert.Throws<EvalTaskException>(() => TaskLoader.LoadOne(MakeTask(root, "bad4", """{ "prompt": "p", "successCommands": ["x"], "maxTurns": 0 }""")));
        Assert.Throws<EvalTaskException>(() => TaskLoader.LoadOne(MakeTask(root, "bad5", """{ "prompt": "p", "successCommands": ["x"] }""", fixture: false)));
        Assert.Throws<EvalTaskException>(() => TaskLoader.LoadOne(MakeTask(root, "bad6", "{ not json")));
    }

    [Fact]
    public void Shipped_tasks_load()
    {
        var dir = AppContext.BaseDirectory;
        string? tasks = null;
        for (var d = new DirectoryInfo(dir); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "evals", "tasks"))) { tasks = Path.Combine(d.FullName, "evals", "tasks"); break; }
        Assert.NotNull(tasks);
        var all = TaskLoader.LoadAll(tasks!);
        Assert.True(all.Count >= 3);
        Assert.Contains(all, t => t.Name == "rename-symbol");
    }

    [Fact]
    public void Filter_by_name_and_tag()
    {
        var root = Temp();
        MakeTask(root, "a", """{ "prompt": "p", "successCommands": ["x"], "tags": ["t1"] }""");
        MakeTask(root, "b", """{ "prompt": "p", "successCommands": ["x"], "tags": ["t2"] }""");
        var all = TaskLoader.LoadAll(root);
        Assert.Equal(["a", "b"], all.Select(t => t.Name));
        Assert.Equal(["b"], TaskLoader.Filter(all, [], "t2").Select(t => t.Name));
        Assert.Equal(["a"], TaskLoader.Filter(all, ["a"], null).Select(t => t.Name));
        Assert.Throws<EvalTaskException>(() => TaskLoader.Filter(all, ["zzz"], null));
    }

    [Fact]
    public void Collector_counts_events()
    {
        var c = new MetricsCollector();
        c.Observe(new ToolCallStarted("1", "read_file", null));
        c.Observe(new ToolCallStarted("2", "write_file", null));
        c.Observe(new ToolCallCompleted("1", "read_file", "ok", false));
        c.Observe(new ToolCallCompleted("2", "write_file", "ERROR", true));
        c.Observe(new ApprovalResolved("r", "write_file", ApprovalDecision.Reject));
        c.Observe(new ApprovalResolved("r2", "write_file", ApprovalDecision.Approve));
        c.Observe(new TurnCompleted(false, 100, 20));
        c.Observe(new TurnCompleted(false, 50, null));
        Assert.Equal((2, 1, 1, 2, 150L, 20L), (c.ToolCalls, c.FailedToolCalls, c.RejectedApprovals, c.Turns, c.InputTokens, c.OutputTokens));
        Assert.Equal(0, c.CachedInputTokens);
        c.Observe(new TurnCompleted(false, 400, 10, CachedInputTokens: 300, ModelCalls: 2));
        Assert.Equal((550L, 300L), (c.InputTokens, c.CachedInputTokens));
        c.Observe(new TurnError(new Error("x", "boom")));
        Assert.Equal("boom", c.Error);
    }

    private static RunMetrics Run(string task, int n, bool ok, int tools, double secs) =>
        new() { Task = task, Run = n, Success = ok, Turns = 1, ToolCalls = tools, WallSeconds = secs, InputTokens = 100, OutputTokens = 10, CachedInputTokens = n == 1 ? 80 : 0,
                Checks = [new CheckResult("dotnet test", ok ? 0 : 1)] };

    [Fact]
    public void Aggregates_and_renders_summary()
    {
        var runs = new[] { Run("b", 1, true, 4, 10), Run("a", 1, true, 2, 4), Run("a", 2, false, 6, 8) };
        var agg = Summary.Aggregate(runs);
        Assert.Equal(["a", "b"], agg.Select(s => s.Task));
        Assert.Equal(0.5, agg[0].SuccessRate);
        Assert.Equal(4, agg[0].AvgToolCalls);
        Assert.Equal(6, agg[0].AvgWallSeconds);

        var md = Summary.RenderMarkdown(runs, "T", "m1", false, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        Assert.Contains("| a | 2 | 1/2 (50%) |", md);
        Assert.Equal(40, agg[0].AvgCachedInputTokens);
        Assert.Contains("| Avg in tokens | Avg cached in | Avg out tokens |", md);
        Assert.Contains("| 100 | 40 | 10 |", md);        // task a: 80 and 0 cached of 100 input
        Assert.Contains("| 100 | 53 | 10 |", md);        // total: 160 / 3
        var mainTable = md[..md.IndexOf("\n## ", StringComparison.Ordinal)];   // the sections after it have their own tables
        Assert.All(mainTable.Split('\n').Where(l => l.StartsWith('|')), l => Assert.Equal(12, l.Trim().Count(ch => ch == '|')));
        Assert.Contains("| TOTAL | 3 | 2/3 (67%) |", md);
        Assert.Contains("- lessons: without", md);
        Assert.Contains("a #2: `dotnet test` exit 1", md);
    }

    [Fact]
    public void Json_line_is_camel_case_single_line()
    {
        var line = Run("a", 1, true, 2, 1.5).ToJsonLine();
        Assert.DoesNotContain('\n', line);
        Assert.Contains("\"failedToolCalls\":0", line);
        Assert.Contains("\"task\":\"a\"", line);
        Assert.Contains("\"cachedInputTokens\":80", line);
    }

    [Fact]
    public void Fixture_copy_skips_build_output()
    {
        var src = Temp();
        Directory.CreateDirectory(Path.Combine(src, "Lib", "obj"));
        File.WriteAllText(Path.Combine(src, "Lib", "A.cs"), "a");
        File.WriteAllText(Path.Combine(src, "Lib", "obj", "junk.cs"), "j");
        File.WriteAllText(Path.Combine(src, "root.txt"), "r");
        var dst = Path.Combine(Temp(), "out");
        Fixture.Copy(src, dst);
        Assert.True(File.Exists(Path.Combine(dst, "Lib", "A.cs")));
        Assert.True(File.Exists(Path.Combine(dst, "root.txt")));
        Assert.False(Directory.Exists(Path.Combine(dst, "Lib", "obj")));
    }

    [Fact]
    public async Task Success_checker_reports_exit_codes()
    {
        var dir = Temp();
        var r = await SuccessChecker.RunAsync(["exit 0", "exit 3"], dir, TimeSpan.FromSeconds(30));
        Assert.Equal([0, 3], r.Select(x => x.ExitCode));
    }

    [Fact]
    public void Lessons_switch_moves_away_and_restores()
    {
        var root = Temp();
        var lessons = Path.Combine(root, ".ass", "lessons");
        Directory.CreateDirectory(lessons);
        File.WriteAllText(Path.Combine(lessons, "l.md"), "x");
        Assert.Equal(lessons, LessonsSwitch.FindLessonsDirectory(Path.Combine(root, ".ass")));

        using (LessonsSwitch.Apply(lessons, enabled: false))
            Assert.False(Directory.Exists(lessons));
        Assert.True(File.Exists(Path.Combine(lessons, "l.md")));

        using (LessonsSwitch.Apply(lessons, enabled: true))
            Assert.True(Directory.Exists(lessons));

        var ws = Temp();
        LessonsSwitch.CopyInto(lessons, ws);
        Assert.True(File.Exists(Path.Combine(ws, ".ass", "lessons", "l.md")));
    }

    [Fact]
    public void Options_parse()
    {
        var o = EvalOptions.Parse(["--repeat", "3", "--without-lessons", "--tasks", "a, b", "--tag", "x", "--model", "m"]);
        Assert.Equal(3, o.Repeat);
        Assert.False(o.WithLessons);
        Assert.Equal(["a", "b"], o.Tasks);
        Assert.Equal("m", o.Model);
        Assert.True(EvalOptions.Parse([]).WithLessons);
        Assert.Throws<ArgumentException>(() => EvalOptions.Parse(["--repeat", "0"]));
        Assert.Throws<ArgumentException>(() => EvalOptions.Parse(["--nope"]));
    }

    [Fact]
    public void Options_parse_parallel()
    {
        Assert.Equal(1, EvalOptions.Parse([]).Parallel);
        Assert.Equal(4, EvalOptions.Parse(["--parallel", "4"]).Parallel);
        Assert.Throws<ArgumentException>(() => EvalOptions.Parse(["--parallel", "0"]));
        Assert.Throws<ArgumentException>(() => EvalOptions.Parse(["--parallel", "x"]));
        Assert.Throws<ArgumentException>(() => EvalOptions.Parse(["--parallel"]));
        Assert.Contains("--parallel", EvalOptions.Usage);
    }

    [Fact]
    public void Plan_orders_runs_by_task_then_repeat()
    {
        EvalTask T(string n) => new(n, "p", "execute", ["x"], 1, [], ".");
        var plan = RunScheduler.Plan([T("a"), T("b")], 2);
        Assert.Equal(["a#1", "a#2", "b#1", "b#2"], plan.Select(j => $"{j.Task.Name}#{j.Run}"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(16)]
    public async Task Scheduler_bounds_concurrency_and_reports_in_job_order(int parallel)
    {
        var jobs = Enumerable.Range(0, 12).ToList();
        int current = 0, peak = 0, inCallback = 0;
        var reported = new List<int>();
        var results = await RunScheduler.RunAsync(jobs, parallel,
            async (j, _) =>
            {
                var now = Interlocked.Increment(ref current);
                int seen;
                while (now > (seen = Volatile.Read(ref peak)) && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
                await Task.Delay((12 - j) * 5); // earlier jobs finish later, so completion order differs from job order
                Interlocked.Decrement(ref current);
                return j * 10;
            },
            (j, r) =>
            {
                Assert.Equal(1, Interlocked.Increment(ref inCallback)); // never concurrent
                Assert.Equal(j * 10, r);
                reported.Add(j);
                Interlocked.Decrement(ref inCallback);
            });
        Assert.Equal(jobs.Select(j => j * 10), results);
        Assert.Equal(jobs, reported);
        Assert.InRange(peak, 1, Math.Min(parallel, jobs.Count));
        if (parallel > 1) Assert.True(peak > 1, "jobs should overlap when parallel > 1");
    }

    [Fact]
    public async Task Scheduler_with_parallel_one_reports_each_job_before_starting_the_next()
    {
        var log = new List<string>();
        await RunScheduler.RunAsync([1, 2, 3], 1,
            async (j, _) => { lock (log) log.Add($"start {j}"); await Task.Yield(); return j; },
            (j, _) => { lock (log) log.Add($"done {j}"); });
        Assert.Equal(["start 1", "done 1", "start 2", "done 2", "start 3", "done 3"], log);
    }

    [Fact]
    public async Task Scheduler_stops_starting_jobs_after_cancellation()
    {
        using var cts = new CancellationTokenSource();
        var reported = new List<int>();
        var results = await RunScheduler.RunAsync(Enumerable.Range(0, 10).ToList(), 2,
            async (j, _) => { await Task.Delay(20); if (j == 1) cts.Cancel(); return j; },
            (j, _) => reported.Add(j), cts.Token);
        Assert.InRange(results.Count, 2, 9); // jobs in flight finish; nothing new starts once cancelled
        Assert.Equal(Enumerable.Range(0, results.Count), results);
        Assert.Equal(results, reported);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => RunScheduler.RunAsync([1], 0, (j, _) => Task.FromResult(j)));
    }

    private static string ShippedTasks()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "evals", "tasks"))) return Path.Combine(d.FullName, "evals", "tasks");
        throw new InvalidOperationException("evals/tasks not found");
    }

    [Fact]
    public async Task Restore_creates_project_assets_before_the_agent_opens_the_workspace()
    {
        var ws = Temp();
        Fixture.Copy(Path.Combine(ShippedTasks(), "fix-failing-test", "fixture"), ws);
        Assert.Equal("Fixture.slnx", Fixture.FindRestoreTarget(ws));
        Assert.Equal(0, await Fixture.RestoreAsync(ws, TimeSpan.FromMinutes(5)));
        Assert.True(File.Exists(Path.Combine(ws, "Lib", "obj", "project.assets.json")));
        Assert.True(File.Exists(Path.Combine(ws, "Checks", "obj", "project.assets.json")));

        var empty = Temp();
        Assert.Null(Fixture.FindRestoreTarget(empty));
        Assert.Null(await Fixture.RestoreAsync(empty, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void Shipped_tasks_run_checks_without_rebuilding_after_the_solution_build()
    {
        foreach (var t in TaskLoader.LoadAll(ShippedTasks()).Where(t => t.Source is null))   // tasks from commits have no fixture
        {
            var build = t.SuccessCommands.ToList().FindIndex(c => c.StartsWith("dotnet build Fixture.slnx"));
            var slnx = File.ReadAllText(Path.Combine(t.FixtureDirectory, "Fixture.slnx"));
            for (var i = 0; i < t.SuccessCommands.Count; i++)
            {
                var c = t.SuccessCommands[i];
                if (!c.StartsWith("dotnet run --project ")) continue;
                var project = c.Split(' ')[3];
                Assert.True(build >= 0 && build < i, $"{t.Name}: '{c}' must come after the solution build");
                Assert.Contains($"{project}/{project}.csproj", slnx); // --no-build is only valid for projects the solution build covers
                Assert.Contains("--no-build", c);
            }
        }
    }

    [Fact]
    public async Task Approval_handler_rejects_paths_outside_workspace()
    {
        var ws = Temp();
        var h = new WorkspaceApprovalHandler(ws);
        ValueTask<ApprovalDecision> Ask(string path) => h.DecideAsync(new ToolApprovalRequest("1", "write_file", new Dictionary<string, object?> { ["path"] = path }, null), default);
        Assert.Equal(ApprovalDecision.Approve, await Ask("src/A.cs"));
        Assert.Equal(ApprovalDecision.Approve, await Ask(Path.Combine(ws, "Lib", "A.cs")));
        Assert.Equal(ApprovalDecision.Reject, await Ask("../outside.txt"));
        Assert.Equal(ApprovalDecision.Reject, await Ask("/etc/passwd"));
    }
}
