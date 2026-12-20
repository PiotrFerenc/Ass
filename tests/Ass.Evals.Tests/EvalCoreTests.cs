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
        c.Observe(new TurnError(new Error("x", "boom")));
        Assert.Equal("boom", c.Error);
    }

    private static RunMetrics Run(string task, int n, bool ok, int tools, double secs) =>
        new() { Task = task, Run = n, Success = ok, Turns = 1, ToolCalls = tools, WallSeconds = secs, InputTokens = 100, OutputTokens = 10,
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
