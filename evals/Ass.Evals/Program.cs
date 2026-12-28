using Ass.Evals;

return await EvalProgram.RunAsync(args);

internal static class EvalProgram
{
    public static async Task<int> RunAsync(string[] args)
    {
        EvalOptions o;
        try { o = EvalOptions.Parse(args); }
        catch (ArgumentException ex) { Console.Error.WriteLine(ex.Message); Console.Error.WriteLine(EvalOptions.Usage); return 64; }
        if (o.Help) { Console.WriteLine(EvalOptions.Usage); return 0; }
        if (o.Retrieval is not null) return await Retrieval.RunAndPrintAsync(o.Retrieval, o.Workspace ?? Directory.GetCurrentDirectory(), CancellationToken.None);

        var evalsRoot = FindEvalsRoot();
        var tasksDir = o.TasksDirectory ?? Path.Combine(evalsRoot ?? "evals", "tasks");
        var outDir = o.OutputDirectory ?? Path.Combine(evalsRoot ?? "evals", "results");
        IReadOnlyList<EvalTask> tasks;
        IReadOnlyList<RunMetrics>? baseline = null;
        DryRunScript? script = null;
        try
        {
            tasks = TaskLoader.Filter(TaskLoader.LoadAll(tasksDir), o.Tasks, o.Tag);
            foreach (var t in tasks)
                if (TaskLoader.UnknownTools(t) is { Count: > 0 } unknown)
                    Console.Error.WriteLine($"warning: task '{t.Name}' names tools the agent does not have: {string.Join(", ", unknown)}");
            // Both are read before anything runs: a mistyped path must not cost a whole (paid) run.
            if (o.Baseline is not null)
            {
                if (!File.Exists(o.Baseline)) throw new EvalTaskException($"Baseline not found: {o.Baseline}");
                baseline = RunMetrics.ReadJsonLines(o.Baseline);
                if (baseline.Count == 0) throw new EvalTaskException($"Baseline has no runs: {o.Baseline}");
            }
            if (o.DryRun) script = o.Script is null ? new DryRunScript() : DryRunScript.Load(o.Script);
        }
        catch (EvalTaskException ex) { Console.Error.WriteLine(ex.Message); return 66; }

        if (o.List)
        {
            foreach (var t in tasks) Console.WriteLine($"{t.Name}\t{t.Mode}\tmaxTurns={t.MaxTurns}\t[{string.Join(",", t.Tags)}]{Describe(t)}");
            return 0;
        }
        if (tasks.Count == 0) { Console.Error.WriteLine("No tasks selected."); return 66; }
        if (o.ValidateSources) return await CommitWorkspace.ValidateAsync(tasks, Console.Out, CancellationToken.None) ? 0 : 1;
        if (!o.DryRun && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASS_API_KEY")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENAI_API_KEY")))
        {
            Console.Error.WriteLine("Set ASS_API_KEY (or OPENAI_API_KEY): the eval runs the real agent against a real model. Use --dry-run to exercise the harness without one.");
            return 2;
        }
        if (o.Model is not null && !o.DryRun) Environment.SetEnvironmentVariable("ASS_Ass__Model", o.Model);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var lessons = o.LessonsDirectory ?? LessonsSwitch.FindLessonsDirectory(Directory.GetCurrentDirectory());
        Directory.CreateDirectory(outDir);
        var stamp = DateTimeOffset.UtcNow;
        var baseName = $"{stamp:yyyyMMdd-HHmmss}-{(o.WithLessons ? "with" : "without")}-lessons{(o.DryRun ? "-dry-run" : "")}";
        var jsonl = Path.Combine(outDir, baseName + ".jsonl");
        var environment = new RunEnvironment
        {
            Commit = await RepositoryCommitAsync(Directory.GetCurrentDirectory(), cts.Token),
            Script = script,
            TranscriptDirectory = Path.Combine(outDir, baseName + "-transcripts"),
        };
        IReadOnlyList<RunMetrics> results;

        using (LessonsSwitch.Apply(lessons, o.WithLessons))
        using (var runner = new AgentEvalRunner(o, environment))
        {
            // Console.Out is synchronized, so one WriteLine per line keeps concurrent runs from interleaving mid-line.
            // The result line and the jsonl row are written by the scheduler in plan order, one at a time.
            results = await RunScheduler.RunAsync(
                RunScheduler.Plan(tasks, o.Repeat), o.Parallel,
                (job, ct) =>
                {
                    Console.WriteLine($"[{job.Task.Name}] run {job.Run}/{o.Repeat} ...");
                    return runner.RunAsync(job.Task, job.Run, lessons, ct);
                },
                (job, m) =>
                {
                    File.AppendAllText(jsonl, m.ToJsonLine() + Environment.NewLine);
                    Console.WriteLine($"[{job.Task.Name}]{(o.Parallel > 1 ? $" run {job.Run}/{o.Repeat}" : "")} {(m.Success ? "PASS" : "FAIL")} turns={m.Turns} tools={m.ToolCalls} failed={m.FailedToolCalls} rejected={m.RejectedApprovals} {m.WallSeconds}s{(m.Success ? "" : " - " + Summary.Why(m))}");
                },
                cts.Token);
        }

        // The model and the host are what the runs actually used (resolved from the settings); they are the same for every run.
        var header = new SummaryHeader(o.DryRun ? "Ass eval run (dry run)" : "Ass eval run", stamp, o.WithLessons)
        {
            Model = results.Select(r => r.Model).FirstOrDefault(m => m is not null) ?? o.Model,
            EndpointHost = results.Select(r => r.EndpointHost).FirstOrDefault(h => h is not null),
            Commit = environment.Commit, DryRun = o.DryRun, Parallel = o.Parallel,
        };
        var md = Summary.RenderMarkdown(results, header);
        if (baseline is not null) md += Environment.NewLine + Summary.RenderBaseline(Summary.Compare(baseline, results), Path.GetFileName(o.Baseline!));
        File.WriteAllText(Path.Combine(outDir, baseName + ".md"), md);
        Console.WriteLine();
        Console.WriteLine(md);
        Console.WriteLine($"Results: {jsonl}");
        Console.WriteLine($"Transcripts: {environment.TranscriptDirectory}");
        // The exit code says whether every run succeeded, as before. A regression against the baseline is reported, not encoded:
        // with a few runs per task a lower rate is a signal to look, not a verdict a script should act on.
        return results.All(m => m.Success) ? 0 : 1;
    }

    private static string Describe(EvalTask t)
    {
        var parts = new List<string>();
        if (t.SuccessCommands.Count == 0) parts.Add("no commands");
        if (t.GitInit) parts.Add("gitInit");
        if (t.Source is { } source) parts.Add("commit=" + source.Commit[..7]);
        if (t.InterruptAfterToolCalls is { } calls) parts.Add($"interruptAfterToolCalls={calls}");
        if (t.MaxContextWindowTokens is { } window) parts.Add($"window={window}");
        void Add(string name, IReadOnlyList<string> values) { if (values.Count > 0) parts.Add($"{name}={string.Join(",", values)}"); }
        Add("expectUnchanged", t.ExpectUnchanged);
        Add("requireTools", t.RequireTools);
        Add("forbidTools", t.ForbidTools);
        Add("rejectTools", t.RejectTools);
        if (t.ResponseMustMatch.Count + t.ResponseMustNotMatch.Count > 0) parts.Add($"response checks={t.ResponseMustMatch.Count + t.ResponseMustNotMatch.Count}");
        return parts.Count == 0 ? "" : "\t" + string.Join(" ", parts);
    }

    /// <summary>Short HEAD of the repository the harness runs in, with "+dirty" when there are uncommitted changes; null when git cannot tell.</summary>
    private static async Task<string?> RepositoryCommitAsync(string directory, CancellationToken ct)
    {
        var (code, head) = await ProcessRunner.RunAsync("git", ["rev-parse", "--short", "HEAD"], directory, TimeSpan.FromSeconds(10), ct: ct);
        if (code != 0 || head.Trim().Length == 0) return null;
        var (statusCode, status) = await ProcessRunner.RunAsync("git", ["status", "--porcelain", "--untracked-files=no"], directory, TimeSpan.FromSeconds(20), ct: ct);
        return head.Trim() + (statusCode == 0 && status.Trim().Length > 0 ? "+dirty" : "");
    }

    private static string? FindEvalsRoot()
    {
        for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d is not null; d = d.Parent)
        {
            var c = Path.Combine(d.FullName, "evals");
            if (Directory.Exists(Path.Combine(c, "tasks"))) return c;
        }
        return null;
    }
}
