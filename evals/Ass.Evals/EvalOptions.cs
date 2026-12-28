namespace Ass.Evals;

public sealed record EvalOptions
{
    public IReadOnlyList<string> Tasks { get; init; } = [];
    public string? Tag { get; init; }
    public int Repeat { get; init; } = 1;
    public int Parallel { get; init; } = 1;
    public bool WithLessons { get; init; } = true;
    public string? Model { get; init; }
    public string? TasksDirectory { get; init; }
    public string? OutputDirectory { get; init; }
    public string? LessonsDirectory { get; init; }
    public int TimeoutMinutes { get; init; } = 15;
    public bool KeepWorkspaces { get; init; }
    /// <summary>A previous results .jsonl to compare this run with.</summary>
    public string? Baseline { get; init; }
    /// <summary>Run the whole pipeline with a scripted model instead of an endpoint.</summary>
    public bool DryRun { get; init; }
    /// <summary>Script file for <see cref="DryRun"/> (optional; implies nothing on its own).</summary>
    public string? Script { get; init; }
    /// <summary>Question file: measure search_code without a model instead of running tasks.</summary>
    public string? Retrieval { get; init; }
    /// <summary>Workspace searched with <see cref="Retrieval"/> (default: the current directory).</summary>
    public string? Workspace { get; init; }
    /// <summary>Check the tasks made from commits without a model: they must fail before the commit and pass after it.</summary>
    public bool ValidateSources { get; init; }
    public bool List { get; init; }
    public bool Help { get; init; }

    public static EvalOptions Parse(IReadOnlyList<string> args)
    {
        var o = new EvalOptions();
        for (var i = 0; i < args.Count; i++)
        {
            string Value() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--tasks": o = o with { Tasks = Value().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) }; break;
                case "--tag": o = o with { Tag = Value() }; break;
                case "--repeat":
                    if (!int.TryParse(Value(), out var n) || n < 1) throw new ArgumentException("--repeat needs an integer >= 1.");
                    o = o with { Repeat = n }; break;
                case "--parallel":
                    if (!int.TryParse(Value(), out var p) || p < 1) throw new ArgumentException("--parallel needs an integer >= 1.");
                    o = o with { Parallel = p }; break;
                case "--timeout":
                    if (!int.TryParse(Value(), out var t) || t < 1) throw new ArgumentException("--timeout needs minutes >= 1.");
                    o = o with { TimeoutMinutes = t }; break;
                case "--with-lessons": o = o with { WithLessons = true }; break;
                case "--without-lessons": o = o with { WithLessons = false }; break;
                case "--model": o = o with { Model = Value() }; break;
                case "--tasks-dir": o = o with { TasksDirectory = Value() }; break;
                case "--out": o = o with { OutputDirectory = Value() }; break;
                case "--lessons-dir": o = o with { LessonsDirectory = Value() }; break;
                case "--keep-workspaces": o = o with { KeepWorkspaces = true }; break;
                case "--baseline": o = o with { Baseline = Value() }; break;
                case "--dry-run": o = o with { DryRun = true }; break;
                case "--script": o = o with { Script = Value() }; break;
                case "--retrieval": o = o with { Retrieval = Value() }; break;
                case "--workspace": o = o with { Workspace = Value() }; break;
                case "--validate-sources": o = o with { ValidateSources = true }; break;
                case "--list": o = o with { List = true }; break;
                case "-h" or "--help": o = o with { Help = true }; break;
                default: throw new ArgumentException($"Unknown argument '{args[i]}'.");
            }
        }
        if (o.Script is not null && !o.DryRun) throw new ArgumentException("--script is only used with --dry-run.");
        if (o.Workspace is not null && o.Retrieval is null) throw new ArgumentException("--workspace is only used with --retrieval.");
        return o;
    }

    public const string Usage = """
        Usage: dotnet run --project evals/Ass.Evals -- [options]
          --tasks a,b            run only these tasks (default: all)
          --tag <tag>            run only tasks with this tag
          --repeat N             runs per task (default 1)
          --parallel N           runs executed at the same time (default 1; >1 shares CPU and API limits, so times are not comparable)
          --with-lessons         keep .ass/lessons visible to the agent (default)
          --without-lessons      move .ass/lessons away for the run
          --model <id>           override the model (sets ASS_Ass__Model)
          --timeout <minutes>    wall-clock limit per run (default 15)
          --tasks-dir <dir>      tasks directory (default: evals/tasks found upwards from cwd)
          --out <dir>            results directory (default: evals/results)
          --lessons-dir <dir>    lessons directory (default: .ass/lessons found upwards from cwd)
          --keep-workspaces      do not delete the temp workspaces
          --baseline <jsonl>     compare with a previous results file: per-task deltas, regressions marked (exit code unchanged)
          --dry-run              run the whole pipeline with a scripted model: no endpoint is called, no API key needed
          --script <json>        with --dry-run: what the scripted model answers ({ "default": [steps], "tasks": { "<name>": [steps] } })
          --retrieval <file>     measure how well search_code finds files ("query => file|file" per line); no model, no key
          --workspace <dir>      with --retrieval: the directory searched (default: cwd)
          --validate-sources     check without a model that tasks made from commits fail before the commit and pass after it
          --list                 list tasks and exit
        Exit code: 0 every run succeeded, 1 at least one run failed, 2 no API key, 64 bad arguments, 66 bad tasks, baseline or script.
        Requires ASS_API_KEY (or OPENAI_API_KEY) for a real run.
        """;
}
