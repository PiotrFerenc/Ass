using Ass.Evals;

namespace Ass.Evals.Tests;

/// <summary>Tasks made from commits, interrupted turns and small context windows, all with a scripted model.</summary>
public sealed class CommitTaskTests
{
    /// <summary>A repository with one fix: the parent has "wrong", the commit has "right" and the test that tells them apart.</summary>
    private static async Task<(string TaskDirectory, string Commit)> RepositoryAsync(string extra = "", string check = "sh tests/check.sh")
    {
        var repo = HarnessTests.Temp();
        void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo, path))!); File.WriteAllText(Path.Combine(repo, path), text); }
        async Task<string> Git(params string[] args)
        {
            var (code, output) = await ProcessRunner.RunAsync("git", args, repo, TimeSpan.FromSeconds(30));
            Assert.True(code == 0, output);
            return output.Trim();
        }
        Write("src/value.txt", "wrong\n");
        Write("tests/check.sh", "exit 0\n");
        await Fixture.GitInitAsync(repo);
        Write("src/value.txt", "right\n");
        Write("tests/check.sh", "grep -q right src/value.txt\n");
        await Git("add", "--all");
        await Git("commit", "--quiet", "-m", "fix");
        var commit = await Git("rev-parse", "HEAD");
        Write("evals/tasks/t/task.json", $$"""
            { "prompt": "Fix the value.", "successCommands": ["{{check}}"], "maxTurns": 1, "source": { "commit": "{{commit}}", "hiddenFiles": ["tests/check.sh"] }{{extra}} }
            """);
        return (Path.Combine(repo, "evals", "tasks", "t"), commit);
    }

    private static async Task<RunMetrics> RunAsync(string taskDirectory, params ScriptStep[] steps)
    {
        using var runner = new AgentEvalRunner(new EvalOptions { WithLessons = false, TimeoutMinutes = 5 },
            new RunEnvironment { Script = new DryRunScript(steps), TranscriptDirectory = Path.Combine(taskDirectory, "out") });
        return await runner.RunAsync(TaskLoader.LoadOne(taskDirectory), 1, null, default);
    }

    [Fact]
    public async Task The_agent_starts_before_the_commit_and_never_sees_the_hidden_test()
    {
        var (dir, _) = await RepositoryAsync();
        var r = await RunAsync(dir, ScriptStep.Tool("read_file", ("path", "src/value.txt")), ScriptStep.Tool("read_file", ("path", "tests/check.sh")),
            ScriptStep.Tool("write_file", ("path", "src/value.txt"), ("content", "right\n")), ScriptStep.Text("Fixed."));
        Assert.True(r.Success, Summary.Why(r));
        var transcript = File.ReadAllText(Path.Combine(dir, "out", "t-run1.md"));
        Assert.Contains("wrong", transcript);
        Assert.Contains("exit 0", transcript);
        Assert.DoesNotContain("grep -q right", transcript);
        Assert.False((await RunAsync(dir, ScriptStep.Text("Nothing to do."))).Success);
    }

    [Fact]
    public async Task Hidden_files_are_taken_away_again_after_the_check()
    {
        var ws = HarnessTests.Temp();
        File.WriteAllText(Path.Combine(ws, "a.txt"), "mine");
        using (CommitWorkspace.Reveal(new Dictionary<string, string> { ["a.txt"] = "hidden", ["sub/b.txt"] = "hidden" }, ws))
            Assert.Equal("hidden", File.ReadAllText(Path.Combine(ws, "a.txt")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(ws, "a.txt")));
        Assert.False(File.Exists(Path.Combine(ws, "sub", "b.txt")));
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData("sh tests/check.sh", true)]
    [InlineData("true", false)]    // cannot tell the fix from nothing
    [InlineData("false", false)]   // cannot be solved
    public async Task Validation_demands_failure_before_and_success_after_the_commit(string check, bool valid)
    {
        var (dir, _) = await RepositoryAsync(check: check);
        Assert.Equal(valid, await CommitWorkspace.ValidateAsync([TaskLoader.LoadOne(dir)], TextWriter.Null, default));
    }

    [Fact]
    public async Task An_interrupted_turn_is_continued_with_the_follow_up_prompt()
    {
        var (dir, _) = await RepositoryAsync(""", "interruptAfterToolCalls": 1, "followUpPrompt": "Go on, please." """);
        // The scripted model answers at once, so a step or two can be used up before the cancellation arrives; the write is repeated for that.
        static ScriptStep Write(int n) => ScriptStep.Tool("write_file", ("path", "src/value.txt"), ("content", $"right {n}\n"));
        var r = await RunAsync(dir, [ScriptStep.Tool("read_file", ("path", "src/value.txt")), Write(1), Write(2), Write(3), Write(4), ScriptStep.Text("Fixed.")]);
        Assert.True(r.Success, Summary.Why(r));
        Assert.Equal(2, r.Turns);
        Assert.Contains("Go on, please.", File.ReadAllText(Path.Combine(dir, "out", "t-run1.md")));
        var early = await RunAsync(dir, ScriptStep.Text("Done already."));
        Assert.Contains("before the interruption", early.Error);
    }

    [Fact]
    public async Task A_small_window_makes_the_agent_trim_within_the_turn()
    {
        var (dir, _) = await RepositoryAsync(""", "maxContextWindowTokens": 20000 """);
        var steps = Enumerable.Range(0, 12).Select(i => ScriptStep.Tool("write_file", ("path", $"n{i}.txt"), ("content", string.Concat(Enumerable.Range(0, 300).Select(l => $"{i} {l} some words\n")))))
            .Concat(Enumerable.Range(0, 12).Select(i => ScriptStep.Tool("read_file", ("path", $"n{i}.txt"))))
            .Append(ScriptStep.Tool("write_file", ("path", "src/value.txt"), ("content", "right\n"))).Append(ScriptStep.Text("Fixed.")).ToArray();
        var r = await RunAsync(dir, steps);
        Assert.True(r.Success, Summary.Why(r));
        Assert.True(r.TrimmedResults > 0);
    }

    [Theory]
    [InlineData("""{ "commit": "abc", "hiddenFiles": ["a"] }""", "full commit id")]
    [InlineData("""{ "commit": "0123456789012345678901234567890123456789" }""", "hiddenFiles is required")]
    [InlineData("""{ "commit": "0123456789012345678901234567890123456789", "hiddenFiles": ["../a"] }""", "inside the repository")]
    public void A_senseless_source_is_refused(string source, string problem)
    {
        var dir = Path.Combine(HarnessTests.Temp(), "t");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.json"), $$"""{ "prompt": "p", "successCommands": ["true"], "source": {{source}} }""");
        Assert.Contains(problem, Assert.Throws<EvalTaskException>(() => TaskLoader.LoadOne(dir)).Message);
    }
}
