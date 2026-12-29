using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Evals;
using Microsoft.Extensions.AI;

namespace Ass.Evals.Tests;

/// <summary>These tests replace the process' console streams, so nothing else may run (and write) meanwhile.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConsoleCollection
{
    public const string Name = "console";
}

/// <summary>The command line of the harness: what it prints and which exit code it returns before (or instead of) running anything.</summary>
[Collection(ConsoleCollection.Name)]
public sealed class EvalProgramCliTests
{
    private static async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var (savedOut, savedErr) = (Console.Out, Console.Error);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var exit = await EvalProgram.RunAsync(args);
            return (exit, stdout.ToString().ReplaceLineEndings("\n"), stderr.ToString().ReplaceLineEndings("\n"));
        }
        finally
        {
            Console.SetOut(savedOut);
            Console.SetError(savedErr);
        }
    }

    private static string Tasks(string root)
    {
        var tasks = Path.Combine(root, "tasks");
        HarnessTests.MakeTask(tasks, "alpha", """{ "prompt": "p", "successCommands": ["exit 0"], "tags": ["quick", "edit"], "maxTurns": 5 }""");
        HarnessTests.MakeTask(tasks, "beta", """
            { "prompt": "p", "mode": "plan", "gitInit": true, "expectUnchanged": ["**", "README.md"], "requireTools": ["read_file"],
              "forbidTools": ["write_file", "frobnicate"], "rejectTools": ["run_shell"], "responseMustMatch": ["plan"], "responseMustNotMatch": ["done", "pass"] }
            """);
        Directory.CreateDirectory(Path.Combine(tasks, "not-a-task"));
        return tasks;
    }

    [Theory]
    [InlineData("Unknown argument '--bogus'.", "--bogus")]
    [InlineData("--repeat needs an integer >= 1.", "--repeat", "0")]
    [InlineData("--tasks needs a value.", "--list", "--tasks")]
    [InlineData("--script is only used with --dry-run.", "--script", "s.json")]
    public async Task Bad_arguments_exit_64_with_the_reason_and_the_usage_on_stderr(string message, params string[] args)
    {
        var (exit, stdout, stderr) = await RunAsync(args);
        Assert.Equal(64, exit);
        Assert.StartsWith(message + "\n", stderr);
        Assert.Contains("Usage: dotnet run --project evals/Ass.Evals", stderr);
        Assert.Equal("", stdout);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task Help_prints_the_usage_and_does_nothing_else(string flag)
    {
        var root = HarnessTests.Temp();
        var (exit, stdout, stderr) = await RunAsync(flag, "--tasks-dir", Path.Combine(root, "missing"), "--out", Path.Combine(root, "out"));
        Assert.Equal(0, exit);
        Assert.Contains("--dry-run", stdout);
        Assert.Contains("Exit code: 0 every run succeeded", stdout);
        Assert.Equal("", stderr);
        Assert.False(Directory.Exists(Path.Combine(root, "out")));
    }

    [Fact]
    public async Task List_describes_every_task_warns_about_unknown_tools_and_runs_nothing()
    {
        var root = HarnessTests.Temp();
        var tasks = Tasks(root);
        var outDir = Path.Combine(root, "out");

        var (exit, stdout, stderr) = await RunAsync("--list", "--tasks-dir", tasks, "--out", outDir);

        Assert.Equal(0, exit);
        Assert.Equal(
            "alpha\texecute\tmaxTurns=5\t[quick,edit]\n" +
            "beta\tplan\tmaxTurns=3\t[]\tno commands gitInit expectUnchanged=**,README.md requireTools=read_file forbidTools=write_file,frobnicate rejectTools=run_shell response checks=3\n",
            stdout);
        Assert.Equal("warning: task 'beta' names tools the agent does not have: frobnicate\n", stderr);
        Assert.False(Directory.Exists(outDir));                                   // listing needs no key and writes no results
    }

    [Fact]
    public async Task List_honours_the_name_and_tag_filters_and_an_empty_selection_lists_nothing()
    {
        var root = HarnessTests.Temp();
        var tasks = Tasks(root);
        Assert.Equal("alpha\texecute\tmaxTurns=5\t[quick,edit]\n", (await RunAsync("--list", "--tasks-dir", tasks, "--tag", "quick")).Out);
        Assert.StartsWith("beta\tplan\t", (await RunAsync("--list", "--tasks-dir", tasks, "--tasks", " BETA ")).Out);

        var none = await RunAsync("--list", "--tasks-dir", tasks, "--tag", "no-such-tag");
        Assert.Equal((0, ""), (none.Exit, none.Out));
    }

    [Fact]
    public async Task Problems_with_tasks_baseline_or_selection_exit_66_before_anything_runs()
    {
        var root = HarnessTests.Temp();
        var tasks = Tasks(root);
        var outDir = Path.Combine(root, "out");
        var emptyBaseline = Path.Combine(root, "empty.jsonl");
        File.WriteAllText(emptyBaseline, "\n\n");
        var broken = Path.Combine(root, "broken-tasks");
        HarnessTests.MakeTask(broken, "bad", """{ "prompt": "p" }""");

        async Task Fails(string expected, params string[] args)
        {
            var (exit, stdout, stderr) = await RunAsync([.. args, "--out", outDir, "--dry-run"]);
            Assert.Equal(66, exit);
            Assert.Contains(expected, stderr);
            Assert.Equal("", stdout);
        }
        await Fails("Tasks directory not found: " + Path.Combine(root, "missing"), "--tasks-dir", Path.Combine(root, "missing"));
        await Fails("Unknown task(s): gamma.", "--tasks-dir", tasks, "--tasks", "alpha,gamma");
        await Fails("No tasks selected.", "--tasks-dir", tasks, "--tag", "no-such-tag");
        await Fails("Baseline has no runs: " + emptyBaseline, "--tasks-dir", tasks, "--baseline", emptyBaseline);
        await Fails("Task 'bad': at least one successCommand", "--tasks-dir", broken);
        // a task that cannot be loaded stops even a listing
        Assert.Equal(66, (await RunAsync("--list", "--tasks-dir", broken)).Exit);
        Assert.False(Directory.Exists(outDir));
    }

    [Fact]
    public async Task A_dry_run_with_a_failing_task_exits_1_reports_the_failure_and_leaves_the_model_variable_alone()
    {
        var root = HarnessTests.Temp();
        var tasks = Path.Combine(root, "tasks");
        HarnessTests.MakeTask(tasks, "fails", """{ "prompt": "Do nothing.", "successCommands": ["test -f NEVER.md"], "maxTurns": 2 }""");
        HarnessTests.MakeTask(tasks, "passes", """{ "prompt": "Answer.", "responseMustMatch": ["no model"] }""");
        var outDir = Path.Combine(root, "out");
        var model = Environment.GetEnvironmentVariable("ASS_Ass__Model");

        var (exit, stdout, stderr) = await RunAsync("--tasks-dir", tasks, "--out", outDir, "--dry-run", "--model", "ignored-in-a-dry-run", "--lessons-dir", Path.Combine(root, "no-lessons"));

        Assert.Equal(1, exit);
        Assert.Equal("", stderr);
        Assert.Equal(model, Environment.GetEnvironmentVariable("ASS_Ass__Model"));
        Assert.Contains("[fails] run 1/1 ...\n", stdout);
        Assert.Contains("[fails] FAIL turns=2 ", stdout);
        Assert.Contains("[passes] PASS turns=1 ", stdout);

        var jsonl = Assert.Single(Directory.GetFiles(outDir, "*-with-lessons-dry-run.jsonl"));
        Assert.Contains($"Results: {jsonl}\n", stdout);
        var runs = RunMetrics.ReadJsonLines(jsonl);
        Assert.Equal([("fails", false), ("passes", true)], runs.Select(r => (r.Task, r.Success)));
        Assert.Equal(1, runs[0].Checks.Single().ExitCode);
        Assert.Equal(2, runs[0].Turns);                                           // failing commands earn the second turn, and no more than maxTurns
        var md = File.ReadAllText(Path.ChangeExtension(jsonl, ".md"));
        Assert.Contains("| TOTAL | 2 | 1/2 (50%) |", md);
        Assert.Contains("## Failed runs", md);
        Assert.DoesNotContain("## Against baseline", md);
        Assert.Contains(md.ReplaceLineEndings("\n"), stdout);
    }
}

public sealed class EvalOptionsEdgeTests
{
    [Fact]
    public void Every_option_is_parsed_into_its_own_field_and_the_last_occurrence_wins()
    {
        var o = EvalOptions.Parse(
        [
            "--tasks", " a , b ,, ", "--tag", "quick", "--repeat", "3", "--parallel", "4", "--timeout", "7", "--without-lessons", "--with-lessons", "--without-lessons",
            "--model", "m1", "--model", "m2", "--tasks-dir", "t", "--out", "o", "--lessons-dir", "l", "--keep-workspaces", "--baseline", "b.jsonl", "--dry-run", "--script", "s.json", "--list",
        ]);
        Assert.Equal(["a", "b"], o.Tasks);
        Assert.Equal(("quick", 3, 4, 7, false, "m2"), (o.Tag, o.Repeat, o.Parallel, o.TimeoutMinutes, o.WithLessons, o.Model));
        Assert.Equal(("t", "o", "l", true, "b.jsonl", true, "s.json", true, false), (o.TasksDirectory, o.OutputDirectory, o.LessonsDirectory, o.KeepWorkspaces, o.Baseline, o.DryRun, o.Script, o.List, o.Help));

        var defaults = EvalOptions.Parse([]);
        Assert.Equal(new EvalOptions(), defaults with { Tasks = new EvalOptions().Tasks });
        Assert.Empty(defaults.Tasks);
        Assert.Equal((1, 1, 15, true, false, false), (defaults.Repeat, defaults.Parallel, defaults.TimeoutMinutes, defaults.WithLessons, defaults.DryRun, defaults.KeepWorkspaces));
        Assert.True(EvalOptions.Parse(["-h"]).Help);
        Assert.True(EvalOptions.Parse(["--help"]).Help);
    }

    [Theory]
    [InlineData("--repeat needs an integer >= 1.", "--repeat", "many")]
    [InlineData("--repeat needs an integer >= 1.", "--repeat", "-1")]
    [InlineData("--parallel needs an integer >= 1.", "--parallel", "0")]
    [InlineData("--parallel needs an integer >= 1.", "--parallel", "1.5")]
    [InlineData("--timeout needs minutes >= 1.", "--timeout", "0")]
    [InlineData("--timeout needs minutes >= 1.", "--timeout", "soon")]
    [InlineData("--timeout needs a value.", "--timeout")]
    [InlineData("--tag needs a value.", "--tag")]
    [InlineData("--model needs a value.", "--dry-run", "--model")]
    [InlineData("--tasks-dir needs a value.", "--tasks-dir")]
    [InlineData("--out needs a value.", "--out")]
    [InlineData("--lessons-dir needs a value.", "--lessons-dir")]
    [InlineData("--baseline needs a value.", "--baseline")]
    [InlineData("--script needs a value.", "--dry-run", "--script")]
    [InlineData("Unknown argument 'tasks'.", "tasks")]
    [InlineData("Unknown argument '--Help'.", "--Help")]
    [InlineData("Unknown argument ''.", "")]
    public void Invalid_values_missing_values_and_unknown_arguments_are_named(string message, params string[] args) =>
        Assert.Equal(message, Assert.Throws<ArgumentException>(() => EvalOptions.Parse(args)).Message);
}

public sealed class DryRunEdgeTests
{
    private static List<ChatMessage> Messages(string text) => [new ChatMessage(ChatRole.User, text)];

    [Fact]
    public void Script_arguments_become_plain_values_and_structured_ones_stay_json()
    {
        var root = HarnessTests.Temp();
        var file = Path.Combine(root, "script.json");
        File.WriteAllText(file, """
            { // comments and trailing commas are fine
              "tasks": { "t": [ { "call": " read_file ", "args": { "s": "text", "yes": true, "no": false, "nothing": null, "int": 42, "big": 9007199254740993, "real": 1.5, "list": [1, 2], "obj": { "a": 1 } } }, { "call": "noargs" }, ], },
            }
            """);
        var task = TaskLoader.LoadOne(HarnessTests.MakeTask(root, "t", """{ "prompt": "p", "successCommands": ["exit 0"] }"""));
        var other = TaskLoader.LoadOne(HarnessTests.MakeTask(root, "other", """{ "prompt": "p", "successCommands": ["exit 0"] }"""));

        var script = DryRunScript.Load(file);
        var steps = script.For(task);
        Assert.Equal("read_file", steps[0].Call);                               // the tool name is trimmed
        var args = steps[0].Args!;
        Assert.Equal("text", args["s"]);
        Assert.Equal(true, args["yes"]);
        Assert.Equal(false, args["no"]);
        Assert.Null(args["nothing"]);
        Assert.Equal(42L, args["int"]);
        Assert.Equal(9007199254740993L, args["big"]);
        Assert.Equal(1.5, args["real"]);
        Assert.Equal("[1, 2]", Assert.IsType<System.Text.Json.JsonElement>(args["list"]).GetRawText());
        Assert.Equal(1, Assert.IsType<System.Text.Json.JsonElement>(args["obj"]).GetProperty("a").GetInt32());
        Assert.Empty(steps[1].Args!);
        Assert.Null(steps[1].Say);
        // no "default" in the file: other tasks get the built-in answer
        Assert.Same(DryRunScript.BuiltIn, script.For(other));
    }

    [Theory]
    [InlineData("null", "is empty")]
    [InlineData("[]", "Cannot read the dry-run script")]
    [InlineData("""{ "default": [ { } ] }""", "every step needs exactly one of \"say\" and \"call\"")]
    [InlineData("""{ "default": [ { "call": "  " } ] }""", "every step needs exactly one of")]
    [InlineData("""{ "tasks": { "t": [ { "say": "a", "call": "b" } ] } }""", "every step needs exactly one of")]
    [InlineData("""{ "default": [ { "say": 5 } ] }""", "Cannot read the dry-run script")]
    public void A_script_file_that_is_empty_malformed_or_has_an_ambiguous_step_is_refused(string json, string message)
    {
        var file = Path.Combine(HarnessTests.Temp(), "script.json");
        File.WriteAllText(file, json);
        var ex = Assert.Throws<EvalTaskException>(() => DryRunScript.Load(file));
        Assert.Contains(message, ex.Message);
        Assert.Contains(file, ex.Message);
    }

    [Fact]
    public void A_broken_script_beside_the_task_is_an_error_for_that_task_only_and_an_empty_one_means_no_steps()
    {
        var root = HarnessTests.Temp();
        var broken = TaskLoader.LoadOne(HarnessTests.MakeTask(root, "broken", """{ "prompt": "p", "successCommands": ["exit 0"] }"""));
        File.WriteAllText(Path.Combine(root, "broken", DryRunScript.TaskScriptFileName), "[ { \"say\": ");
        var ambiguous = TaskLoader.LoadOne(HarnessTests.MakeTask(root, "ambiguous", """{ "prompt": "p", "successCommands": ["exit 0"] }"""));
        File.WriteAllText(Path.Combine(root, "ambiguous", DryRunScript.TaskScriptFileName), "[ { } ]");
        var empty = TaskLoader.LoadOne(HarnessTests.MakeTask(root, "empty", """{ "prompt": "p", "successCommands": ["exit 0"] }"""));
        File.WriteAllText(Path.Combine(root, "empty", DryRunScript.TaskScriptFileName), "null");
        var plain = TaskLoader.LoadOne(HarnessTests.MakeTask(root, "plain", """{ "prompt": "p", "successCommands": ["exit 0"] }"""));

        IReadOnlyList<ScriptStep> fallback = [ScriptStep.Text("default")];
        var script = new DryRunScript(fallback, new Dictionary<string, IReadOnlyList<ScriptStep>> { ["plain"] = [ScriptStep.Text("named")] });
        Assert.Contains("Cannot read the dry-run script", Assert.Throws<EvalTaskException>(() => script.For(broken)).Message);
        Assert.Contains("every step needs exactly one of", Assert.Throws<EvalTaskException>(() => script.For(ambiguous)).Message);
        Assert.Empty(script.For(empty));
        Assert.Equal("named", script.For(plain).Single().Say);
        // a task that was not loaded from a directory has no file to look for
        Assert.Same(fallback, script.For(plain with { Name = "unnamed", TaskDirectory = null }));
    }

    [Fact]
    public async Task Scripted_client_replays_steps_in_order_then_says_it_ran_out_and_reports_stable_usage()
    {
        var client = new ScriptedChatClient([ScriptStep.Tool("read_file", ("path", "a.txt"), ("maxLines", 5), ("none", null)), new ScriptStep(Call: "bare"), ScriptStep.Text("All done here.")]);
        Assert.Equal(0, client.Requests);

        var first = await client.GetResponseAsync(Messages(new string('p', 400)));
        var call = Assert.IsType<FunctionCallContent>(Assert.Single(first.Messages.Single().Contents));
        Assert.Equal(("dry-1", "read_file"), (call.CallId, call.Name));
        Assert.Equal("a.txt", call.Arguments!["path"]);
        Assert.Equal(5, call.Arguments["maxLines"]);
        Assert.Null(call.Arguments["none"]);
        Assert.Equal(ChatFinishReason.ToolCalls, first.FinishReason);
        Assert.Equal(("dry-resp-1", "dry-msg-1"), (first.ResponseId, first.Messages.Single().MessageId));
        // 400 prompt characters are 100 tokens; "read_file" + "path" + "a.txt" + "maxLines" + "5" + "none" = 31 characters are 7
        Assert.Equal((100L, 7L, 107L), (first.Usage!.InputTokenCount, first.Usage.OutputTokenCount, first.Usage.TotalTokenCount));

        var second = await client.GetResponseAsync([]);
        Assert.Empty(Assert.IsType<FunctionCallContent>(second.Messages.Single().Contents.Single()).Arguments!);
        Assert.Equal((1L, 1L), (second.Usage!.InputTokenCount, second.Usage.OutputTokenCount));        // never zero

        var third = await client.GetResponseAsync(Messages("x"));
        Assert.Equal(("All done here.", ChatFinishReason.Stop), (third.Text, third.FinishReason));

        var fourth = await client.GetResponseAsync(Messages("x"));
        var fifth = await client.GetResponseAsync(Messages("x"));
        Assert.Equal(DryRunScript.ExhaustedText, fourth.Text);
        Assert.Equal(DryRunScript.ExhaustedText, fifth.Text);
        Assert.Equal(ChatFinishReason.Stop, fifth.FinishReason);
        Assert.Equal(("dry-resp-5", 5), (fifth.ResponseId, client.Requests));
    }

    [Fact]
    public async Task Scripted_client_streams_the_same_step_it_would_return_and_honours_cancellation()
    {
        var client = new ScriptedChatClient([ScriptStep.Text("streamed text"), ScriptStep.Tool("glob", ("pattern", "**/*.cs"))]);

        var text = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync(Messages("hello"))) text.Add(u);
        Assert.Equal("streamed text", string.Concat(text.Select(u => u.Text)));
        Assert.Contains(text, u => u.ResponseId == "dry-resp-1");

        var tool = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync(Messages("hello"))) tool.Add(u);
        var call = Assert.Single(tool.SelectMany(u => u.Contents).OfType<FunctionCallContent>());
        Assert.Equal(("glob", "**/*.cs"), (call.Name, call.Arguments!["pattern"]));
        Assert.Equal(2, client.Requests);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetResponseAsync(Messages("x"), cancellationToken: cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await foreach (var _ in client.GetStreamingResponseAsync(Messages("x"), cancellationToken: cts.Token)) { } });
        Assert.Equal(2, client.Requests);                                       // a cancelled request consumes no step
        Assert.Null(client.GetService(typeof(IChatClient)));
        client.Dispose();
    }

    private sealed class RecordingSettings(AssSettings settings) : ISettingsProvider
    {
        public List<string> Writes { get; } = [];
        public Task<AssSettings> LoadAsync(CancellationToken ct) => Task.FromResult(settings);
        public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct) { Writes.Add("declined " + rootPath); return Task.CompletedTask; }
        public Task SaveSettingAsync(string key, object? value, CancellationToken ct) { Writes.Add("save " + key); return Task.CompletedTask; }
    }

    [Fact]
    public async Task Dry_run_settings_drop_everything_that_belongs_to_a_real_endpoint_and_never_write()
    {
        var real = new AssSettings
        {
            Model = "real-model", AuxiliaryModel = "aux-model", Endpoint = "https://real.example/v1", AuxiliaryEndpoint = "https://aux.example/v1",
            ApiKey = "sk-real-key", Headers = new() { ["Authorization"] = "Bearer real" }, MaxOutputTokens = 1234, AllowedCommands = ["make"],
        };
        var inner = new RecordingSettings(real);
        var dry = new DryRunSettingsProvider(inner);

        var s = await dry.LoadAsync(default);
        Assert.Equal(DryRunSettingsProvider.ModelName, s.Model);
        Assert.Null(s.AuxiliaryModel);
        Assert.Null(s.Endpoint);
        Assert.Null(s.AuxiliaryEndpoint);
        Assert.Null(s.ApiKey);
        Assert.Empty(s.Headers);
        s.Headers["x-new"] = "v";
        Assert.True(s.Headers.ContainsKey("X-NEW"));
        // everything else is what is configured, and the real settings object is not modified
        Assert.Equal((1234, "make"), (s.MaxOutputTokens, s.AllowedCommands.Single()));
        Assert.Equal(("real-model", "sk-real-key", 1), (real.Model, real.ApiKey, real.Headers.Count));

        await dry.SaveSettingAsync("Model", "x", default);
        await dry.RememberGitInitDeclinedAsync("/somewhere", default);
        Assert.Empty(inner.Writes);

        var client = new ScriptedChatClient([]);
        var created = new ScriptedChatClientFactory(client).Create(real);
        Assert.True(created.IsSuccess);
        Assert.Same(client, created.Value);
    }
}

public sealed class WorkspaceEdgeTests
{
    [Fact]
    public async Task A_background_process_that_keeps_the_output_open_does_not_hold_up_the_result()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = HarnessTests.Temp();
        const string script = "echo before; sleep 20 & exit 3";   // like a build server left behind by dotnet
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var run = ProcessRunner.RunAsync("sh", ["-c", script], dir, TimeSpan.FromSeconds(30));
        var checks = SuccessChecker.RunAsync([script], dir, TimeSpan.FromSeconds(30));
        Assert.Equal((3, "before\n"), await run);
        Assert.Equal(3, (await checks).Single().ExitCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task Process_runner_reports_a_program_that_cannot_start_and_passes_arguments_and_environment_without_a_shell()
    {
        var dir = HarnessTests.Temp();
        var (code, output) = await ProcessRunner.RunAsync("ass-no-such-program-" + Guid.NewGuid().ToString("N"), [], dir, TimeSpan.FromSeconds(5));
        Assert.Equal(-1, code);
        Assert.NotEqual("", output);

        // git is what the harness itself runs this way; "$HOME; echo injected" must arrive as one literal argument
        var (ok, echoed) = await ProcessRunner.RunAsync("git", ["-c", "alias.say=!printf '%s|%s' \"$ASS_EVAL_TEST_VAR\" \"$1\" #", "say", "$HOME; echo injected"], dir, TimeSpan.FromSeconds(30),
            new Dictionary<string, string> { ["ASS_EVAL_TEST_VAR"] = "from-env", ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null" });
        Assert.Equal(0, ok);
        Assert.Equal("from-env|$HOME; echo injected", echoed);

        var (failed, message) = await ProcessRunner.RunAsync("git", ["rev-parse", "--verify", "no-such-ref"], dir, TimeSpan.FromSeconds(30));
        Assert.NotEqual(0, failed);
        Assert.NotEqual(-1, failed);
        Assert.Contains("fatal", message);                                       // standard error is part of the output
    }

    [Fact]
    public async Task A_program_or_a_success_command_that_outlives_its_timeout_is_killed_and_reported_as_minus_one()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = HarnessTests.Temp();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal((-1, "timed out"), await ProcessRunner.RunAsync("sleep", ["60"], dir, TimeSpan.FromMilliseconds(300)));
        var checks = await SuccessChecker.RunAsync(["sleep 60", "exit 3"], dir, TimeSpan.FromMilliseconds(300));
        Assert.Equal([new CheckResult("sleep 60", -1), new CheckResult("exit 3", 3)], checks);   // the next command still runs

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Equal((-1, "timed out"), await ProcessRunner.RunAsync("sleep", ["60"], dir, TimeSpan.FromMinutes(5), ct: cts.Token));
        Assert.Equal(-1, (await SuccessChecker.RunAsync(["sleep 60"], dir, TimeSpan.FromMinutes(5), cts.Token)).Single().ExitCode);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Success_commands_run_in_the_workspace_through_the_shell_and_none_means_no_results()
    {
        if (OperatingSystem.IsWindows()) return;
        var dir = HarnessTests.Temp();
        File.WriteAllText(Path.Combine(dir, "here.txt"), "x");
        Assert.Empty(await SuccessChecker.RunAsync([], dir, TimeSpan.FromSeconds(5)));
        var r = await SuccessChecker.RunAsync(["test -f here.txt && test \"$DOTNET_NOLOGO\" = 1", "test -f elsewhere.txt", "echo out; echo err >&2; exit 7"], dir, TimeSpan.FromSeconds(30));
        Assert.Equal([0, 1, 7], r.Select(c => c.ExitCode));
        Assert.Equal("test -f elsewhere.txt", r[1].Command);
    }

    [Fact]
    public void Restore_target_prefers_slnx_then_sln_then_the_first_project_by_name()
    {
        var dir = HarnessTests.Temp();
        Assert.Null(Fixture.FindRestoreTarget(dir));
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllText(Path.Combine(dir, "sub", "Nested.csproj"), "");
        File.WriteAllText(Path.Combine(dir, "readme.md"), "");
        Assert.Null(Fixture.FindRestoreTarget(dir));                             // only the top of the workspace counts

        File.WriteAllText(Path.Combine(dir, "b.csproj"), "");
        File.WriteAllText(Path.Combine(dir, "A.csproj"), "");
        Assert.Equal("A.csproj", Fixture.FindRestoreTarget(dir));                // ordinal order: upper case first
        File.WriteAllText(Path.Combine(dir, "z.sln"), "");
        Assert.Equal("z.sln", Fixture.FindRestoreTarget(dir));
        File.WriteAllText(Path.Combine(dir, "y.slnx"), "");
        File.WriteAllText(Path.Combine(dir, "x.slnx"), "");
        Assert.Equal("x.slnx", Fixture.FindRestoreTarget(dir));
    }

    [Fact]
    public async Task Restore_of_a_workspace_without_a_solution_or_project_does_nothing()
    {
        var dir = HarnessTests.Temp();
        File.WriteAllText(Path.Combine(dir, "a.txt"), "x");
        Assert.Null(await Fixture.RestoreAsync(dir, TimeSpan.FromSeconds(30)));
        Assert.Equal(["a.txt"], Directory.GetFileSystemEntries(dir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Git_init_that_cannot_work_throws_and_names_the_failing_step()
    {
        var dir = HarnessTests.Temp();
        File.WriteAllText(Path.Combine(dir, ".git"), "not a git directory");     // git refuses to initialise over this file
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Fixture.GitInitAsync(dir));
        Assert.StartsWith("gitInit: 'git init --quiet --initial-branch=main' exited with ", ex.Message);
        Assert.Equal("not a git directory", File.ReadAllText(Path.Combine(dir, ".git")));
    }

    [Fact]
    public void Lessons_are_found_upwards_copied_into_a_workspace_and_a_missing_directory_is_no_error()
    {
        var root = HarnessTests.Temp();
        var deep = Path.Combine(root, "repo", "src", "deep");
        Directory.CreateDirectory(deep);
        var lessons = Path.Combine(root, "repo", ".ass", "lessons");
        Directory.CreateDirectory(Path.Combine(lessons, "sub"));
        File.WriteAllText(Path.Combine(lessons, "one.md"), "lesson one");
        File.WriteAllText(Path.Combine(lessons, "sub", "two.md"), "lesson two");

        Assert.Equal(lessons, LessonsSwitch.FindLessonsDirectory(deep));
        Assert.Equal(lessons, LessonsSwitch.FindLessonsDirectory(Path.Combine(root, "repo")));
        // above the repository there is none in this temp tree (the walk goes on to the filesystem root without failing)
        var above = LessonsSwitch.FindLessonsDirectory(root);
        Assert.True(above is null || !above.StartsWith(root, StringComparison.Ordinal));

        var workspace = Path.Combine(root, "ws");
        Directory.CreateDirectory(workspace);
        LessonsSwitch.CopyInto(lessons, workspace);
        Assert.Equal("lesson one", File.ReadAllText(Path.Combine(workspace, ".ass", "lessons", "one.md")));
        Assert.Equal("lesson two", File.ReadAllText(Path.Combine(workspace, ".ass", "lessons", "sub", "two.md")));

        var bare = Path.Combine(root, "bare");
        Directory.CreateDirectory(bare);
        LessonsSwitch.CopyInto(null, bare);
        LessonsSwitch.CopyInto(Path.Combine(root, "nope"), bare);
        Assert.Empty(Directory.GetFileSystemEntries(bare));
    }

    [Fact]
    public void Lessons_switch_leaves_things_alone_when_enabled_missing_or_already_put_back()
    {
        var root = HarnessTests.Temp();
        var lessons = Path.Combine(root, ".ass", "lessons");
        Directory.CreateDirectory(lessons);
        File.WriteAllText(Path.Combine(lessons, "one.md"), "x");

        using (LessonsSwitch.Apply(lessons, enabled: true)) Assert.True(File.Exists(Path.Combine(lessons, "one.md")));
        using (LessonsSwitch.Apply(null, enabled: false)) { }
        using (LessonsSwitch.Apply(Path.Combine(root, "missing"), enabled: false)) Assert.False(Directory.Exists(Path.Combine(root, "missing")));

        // Someone recreated the directory while it was parked: the newer one is not overwritten and the parked copy is kept.
        var parked = LessonsSwitch.Apply(lessons, enabled: false);
        Assert.False(Directory.Exists(lessons));
        Directory.CreateDirectory(lessons);
        File.WriteAllText(Path.Combine(lessons, "new.md"), "newer");
        parked.Dispose();
        parked.Dispose();
        Assert.Equal(["new.md"], Directory.GetFiles(lessons).Select(Path.GetFileName));
        var kept = Assert.Single(Directory.GetDirectories(Path.Combine(root, ".ass"), "lessons.disabled-*"));
        Assert.Equal("x", File.ReadAllText(Path.Combine(kept, "one.md")));
    }

    [Fact]
    public void Template_copy_overwrites_existing_files_and_fixture_copy_skips_agent_and_git_directories_at_any_depth()
    {
        var root = HarnessTests.Temp();
        var src = Path.Combine(root, "src");
        foreach (var f in new[] { "a.txt", "Lib/A.cs", "Lib/bin/x.dll", "Lib/OBJ/y.json", ".git/HEAD", "Lib/.ass/state.json", "binary/keep.txt" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(src, f))!);
            File.WriteAllText(Path.Combine(src, f), "new " + f);
        }
        var dst = Path.Combine(root, "dst");
        Directory.CreateDirectory(dst);
        File.WriteAllText(Path.Combine(dst, "a.txt"), "old");
        File.WriteAllText(Path.Combine(dst, "untouched.txt"), "stays");

        Fixture.Copy(src, dst);
        string[] Rel(string d) => [.. Directory.GetFiles(d, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(d, f).Replace('\\', '/')).Order(StringComparer.Ordinal)];
        Assert.Equal(["Lib/A.cs", "a.txt", "binary/keep.txt", "untouched.txt"], Rel(dst));
        Assert.Equal("new a.txt", File.ReadAllText(Path.Combine(dst, "a.txt")));

        var all = Path.Combine(root, "all");
        Fixture.CopyAll(src, all);
        Assert.Equal(Rel(src), Rel(all));

        var temp = Fixture.CreateTempDirectory();
        try
        {
            Assert.True(Directory.Exists(temp));
            Assert.Empty(Directory.GetFileSystemEntries(temp));
            Assert.NotEqual(temp, Fixture.CreateTempDirectory());
        }
        finally { Directory.Delete(temp); }
    }
}

public sealed class TranscriptEdgeTests
{
    [Fact]
    public void Runner_notes_mode_changes_recalled_lessons_errors_and_cancelled_turns_are_recorded_in_order()
    {
        var t = new TranscriptRecorder();
        t.Header(new RunMetrics { Task = "task", Run = 1, Mode = "execute", WithLessons = false });
        t.UserTurn(1, "go");
        t.Observe(new LessonsRecalled(["Use the startup project", "Run tests first"], ["l1", "l2"]));
        t.Observe(new TextDelta("Thinking"));
        t.Observe(new TextDelta(" aloud.  "));
        t.Observe(new ModeChanged("plan"));
        t.Observe(new ToolCallStarted("1", "git_status", null));
        t.Observe(new ToolCallStarted("2", "glob", new Dictionary<string, object?>()));
        t.Observe(new ToolCallCompleted("1", "git_status", null, false));
        t.Observe(new VerificationRequested(["write_file", "edit_file"]));
        t.Observe(new TextDelta("   "));
        t.Observe(new TurnError(Error.Of("llm.failed", "the endpoint said no")));
        t.Observe(new TurnCompleted(true, null, null));
        t.Checks([]);
        t.Outcome(new RunMetrics { Task = "task", Run = 1, Success = false, Error = "the endpoint said no", Turns = 1, ToolCalls = 2, FailedToolCalls = 1, RejectedApprovals = 3, InputTokens = 10, CachedInputTokens = 4, OutputTokens = 5, WallSeconds = 1.5 });
        var text = t.ToString().ReplaceLineEndings("\n");

        Assert.Contains("- model: (unknown)\n- lessons: without\n", text);     // no endpoint host and no commit lines when they are unknown
        Assert.DoesNotContain("endpoint host", text);
        Assert.DoesNotContain("commit", text);
        string[] expectedOrder =
        [
            "## Turn 1", "**User:**", "go", "- lessons recalled: Use the startup project; Run tests first", "**Assistant:**", "Thinking aloud.", "- mode changed to plan",
            "- tool call `git_status` {}", "- tool call `glob` {}", "  - result of `git_status` (ok): ", "- the runner asked for verification after edits by: write_file, edit_file",
            "- TURN ERROR: the endpoint said no", "_Turn usage: 0 input tokens (0 cached), 0 output tokens, 0 model call(s), CANCELLED._", "## Outcome", "- result: FAIL",
            "- error: the endpoint said no", "- turns 1, tool calls 2 (1 failed), rejected approvals 3, tokens in/cached/out 10/4/5, 1.5 s",
        ];
        var at = 0;
        foreach (var line in expectedOrder)
        {
            var found = text.IndexOf(line, at, StringComparison.Ordinal);
            Assert.True(found >= 0, $"missing or out of order: {line}\n{text}");
            at = found + line.Length;
        }
        Assert.Equal(1, text.Split("**Assistant:**").Length - 1);                 // whitespace-only text is not an assistant message
        Assert.DoesNotContain("Success commands:", text);
    }

    [Fact]
    public void Arguments_that_cannot_be_serialised_are_still_shown_and_long_values_keep_head_and_tail()
    {
        var t = new TranscriptRecorder(s => s.Replace("hunter2", "[redacted]"));
        t.Observe(new ToolCallStarted("1", "odd", new Dictionary<string, object?> { ["pointer"] = typeof(string).GetMethod("ToString", Type.EmptyTypes)!.MethodHandle.Value, ["secret"] = "hunter2" }));
        var text = t.ToString();
        Assert.Contains("- tool call `odd` {pointer: ", text);
        Assert.Contains("secret: [redacted]}", text);
        Assert.DoesNotContain("hunter2", text);

        Assert.Equal("short", TranscriptRecorder.Bounded("short", 5));
        Assert.Equal("aaaaaa ...[90 chars omitted]... bbbb", TranscriptRecorder.Bounded(new string('a', 50) + new string('b', 50), 10));
    }
}
