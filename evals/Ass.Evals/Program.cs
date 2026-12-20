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

        var evalsRoot = FindEvalsRoot();
        var tasksDir = o.TasksDirectory ?? Path.Combine(evalsRoot ?? "evals", "tasks");
        var outDir = o.OutputDirectory ?? Path.Combine(evalsRoot ?? "evals", "results");
        IReadOnlyList<EvalTask> tasks;
        try { tasks = TaskLoader.Filter(TaskLoader.LoadAll(tasksDir), o.Tasks, o.Tag); }
        catch (EvalTaskException ex) { Console.Error.WriteLine(ex.Message); return 66; }

        if (o.List)
        {
            foreach (var t in tasks) Console.WriteLine($"{t.Name}\t{t.Mode}\tmaxTurns={t.MaxTurns}\t[{string.Join(",", t.Tags)}]");
            return 0;
        }
        if (tasks.Count == 0) { Console.Error.WriteLine("No tasks selected."); return 66; }
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ASS_API_KEY")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENAI_API_KEY")))
        {
            Console.Error.WriteLine("Set ASS_API_KEY (or OPENAI_API_KEY): the eval runs the real agent against a real model.");
            return 2;
        }
        if (o.Model is not null) Environment.SetEnvironmentVariable("ASS_Ass__Model", o.Model);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        var lessons = o.LessonsDirectory ?? LessonsSwitch.FindLessonsDirectory(Directory.GetCurrentDirectory());
        Directory.CreateDirectory(outDir);
        var stamp = DateTimeOffset.UtcNow;
        var baseName = $"{stamp:yyyyMMdd-HHmmss}-{(o.WithLessons ? "with" : "without")}-lessons";
        var jsonl = Path.Combine(outDir, baseName + ".jsonl");
        var results = new List<RunMetrics>();

        using (LessonsSwitch.Apply(lessons, o.WithLessons))
        {
            var runner = new AgentEvalRunner(o);
            foreach (var task in tasks)
                for (var r = 1; r <= o.Repeat && !cts.IsCancellationRequested; r++)
                {
                    Console.WriteLine($"[{task.Name}] run {r}/{o.Repeat} ...");
                    var m = await runner.RunAsync(task, r, lessons, cts.Token);
                    results.Add(m);
                    File.AppendAllText(jsonl, m.ToJsonLine() + Environment.NewLine);
                    Console.WriteLine($"[{task.Name}] {(m.Success ? "PASS" : "FAIL")} turns={m.Turns} tools={m.ToolCalls} failed={m.FailedToolCalls} rejected={m.RejectedApprovals} {m.WallSeconds}s{(m.Error is null ? "" : " error: " + m.Error)}");
                }
        }

        var md = Summary.RenderMarkdown(results, "Ass eval run", o.Model, o.WithLessons, stamp);
        File.WriteAllText(Path.Combine(outDir, baseName + ".md"), md);
        Console.WriteLine();
        Console.WriteLine(md);
        Console.WriteLine($"Results: {jsonl}");
        return results.All(m => m.Success) ? 0 : 1;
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
