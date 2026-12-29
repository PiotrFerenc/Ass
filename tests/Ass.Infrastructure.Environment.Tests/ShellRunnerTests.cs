using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

public class ShellRunnerTests
{
    private static ShellRunner Runner(TestDir d) => new(d.Workspace());
    private static bool Unix => !OperatingSystem.IsWindows();

    [Fact]
    public async Task Runs_command_in_root_and_merges_stderr()
    {
        if (!Unix) return;
        using var d = new TestDir();
        var r = await Runner(d).RunAsync(new ShellRequest("pwd; echo err 1>&2; exit 3"), default);
        Assert.True(r.IsSuccess);
        Assert.Equal(3, r.Value.ExitCode);
        Assert.Contains(d.Workspace().RootPath, r.Value.Output);
        Assert.Contains("err", r.Value.Output);
        Assert.False(r.Value.TimedOut);
    }

    [Fact]
    public async Task Output_and_errors_keep_the_order_they_were_written_in()
    {
        if (!Unix) return;
        using var d = new TestDir();
        var r = await Runner(d).RunAsync(new ShellRequest("for i in $(seq 1 300); do echo \"o$i\"; echo \"e$i\" 1>&2; done"), default);
        Assert.Equal(string.Concat(Enumerable.Range(1, 300).Select(i => $"o{i}\ne{i}\n")), r.Value.Output);
    }

    [Theory]
    [InlineData("echo \"it's $((1+1))\" '$1' \"$#\"", "it's 2 $1 0\n", 0)]
    [InlineData("echo a # comment", "a\n", 0)]
    [InlineData("echo a\nfalse", "a\n", 1)]
    [InlineData("echo hidden 2>/dev/null 1>&2; exit 7", "", 7)]
    public async Task A_command_runs_exactly_as_written(string command, string output, int exitCode)
    {
        if (!Unix) return;
        using var d = new TestDir();
        var r = await Runner(d).RunAsync(new ShellRequest(command), default);
        Assert.Equal((output, exitCode), (r.Value.Output, r.Value.ExitCode));
    }

    [Fact]
    public async Task Working_directory_is_confined()
    {
        if (!Unix) return;
        using var d = new TestDir(); Directory.CreateDirectory(d.InRoot("sub"));
        var ok = await Runner(d).RunAsync(new ShellRequest("pwd", "sub"), default);
        Assert.EndsWith("sub", ok.Value.Output.Trim());
        var bad = await Runner(d).RunAsync(new ShellRequest("pwd", "../outside"), default);
        Assert.Equal("path.outside_root", bad.Error?.Code);
        var missing = await Runner(d).RunAsync(new ShellRequest("pwd", "nope"), default);
        Assert.Equal("shell.invalid_cwd", missing.Error?.Code);
    }

    [Fact]
    public async Task Timeout_kills_and_flags()
    {
        if (!Unix) return;
        using var d = new TestDir();
        var r = await Runner(d).RunAsync(new ShellRequest("echo start; sleep 30", Timeout: TimeSpan.FromMilliseconds(700)), default);
        Assert.True(r.Value.TimedOut);
        Assert.Contains("start", r.Value.Output);
        Assert.True(r.Value.Duration < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Output_is_capped_with_truncation_flag()
    {
        if (!Unix) return;
        using var d = new TestDir();
        var r = await Runner(d).RunAsync(new ShellRequest("head -c 500000 /dev/zero | tr '\\0' 'a'", MaxOutputBytes: 2048), default);
        Assert.True(r.Value.OutputTruncated);
        Assert.Equal(2048, r.Value.Output.Count(c => c == 'a') - "omitted bytes of output".Count(c => c == 'a'));
        Assert.Contains($"[... {500000 - 2048} bytes of output omitted ...]", r.Value.Output);
        Assert.Null(r.Value.OutputFile);
        Assert.Equal(0, r.Value.ExitCode);
    }

    [Fact]
    public async Task The_end_of_a_long_output_is_kept_and_all_of_it_is_saved()
    {
        if (!Unix) return;
        using var d = new TestDir();
        var request = new ShellRequest("echo FIRST; seq 1 20000; echo 'error: LAST' 1>&2; sleep 0.2", MaxOutputBytes: 4096) { SaveOutputOver = 2000 };
        var r = (await Runner(d).RunAsync(request, default)).Value;
        Assert.StartsWith("FIRST\n1\n", r.Output);
        Assert.Contains("error: LAST", r.Output);
        Assert.StartsWith(ShellRunner.OutputDirectory + "/", r.OutputFile);
        var saved = File.ReadAllText(d.InRoot(r.OutputFile!)).Split('\n');
        Assert.Equal("FIRST", saved[0]);
        Assert.Contains("10000", saved);
        Assert.Contains("20000", saved);
        for (var i = 0; i < ShellRunner.KeepOutputFiles + 2; i++) await Runner(d).RunAsync(request with { Command = "seq 1 2000" }, default);
        Assert.Equal(ShellRunner.KeepOutputFiles, Directory.GetFiles(d.InRoot(ShellRunner.OutputDirectory)).Length);
        Assert.Null((await Runner(d).RunAsync(request with { Command = "echo short" }, default)).Value.OutputFile);
    }

    [Theory]
    [InlineData(1)] [InlineData(7)] [InlineData(1000)]
    public void Capture_keeps_whole_characters_and_loses_nothing_that_fits(int chunk)
    {
        var text = string.Concat(Enumerable.Range(0, 300).Select(i => i % 3 == 0 ? "ż" : i % 3 == 1 ? "a" : "€"));
        string Run(int cap)
        {
            using var c = new OutputCapture(cap);
            for (var i = 0; i < text.Length; i += chunk) c.Append(text.AsSpan(i, Math.Min(chunk, text.Length - i)));
            return c.ToString();
        }
        Assert.Equal(text, Run(600));
        var cut = Run(100);
        Assert.StartsWith(text[..10], cut);
        Assert.EndsWith(text[^20..], cut);
        Assert.DoesNotContain('\uFFFD', cut);
    }

    [Fact]
    public async Task Timeout_kills_whole_process_tree()
    {
        if (!Unix) return;
        using var d = new TestDir();
        var r = await Runner(d).RunAsync(new ShellRequest("sleep 300 & echo $!; wait", Timeout: TimeSpan.FromMilliseconds(800)), default);
        var pid = int.Parse(r.Value.Output.Trim().Split('\n')[0]);
        Assert.True(await Gone(pid), "grandchild process survived");
    }

    [Fact]
    public async Task Cancellation_kills_tree_and_throws()
    {
        if (!Unix) return;
        using var d = new TestDir();
        var pidFile = d.InRoot("pid");
        using var cts = new CancellationTokenSource();
        var task = Runner(d).RunAsync(new ShellRequest($"sleep 300 & echo $! > pid; wait"), cts.Token);
        for (var i = 0; i < 50 && !(File.Exists(pidFile) && File.ReadAllText(pidFile).Trim().Length > 0); i++) await Task.Delay(100);
        var pid = int.Parse(File.ReadAllText(pidFile).Trim());
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.True(await Gone(pid), "grandchild process survived cancellation");
    }

    [Fact]
    public async Task Background_children_of_finished_command_do_not_leak_or_hang()
    {
        if (!Unix) return;
        using var d = new TestDir();
        var r = await Runner(d).RunAsync(new ShellRequest("sleep 300 & echo $!"), default);
        var pid = int.Parse(r.Value.Output.Trim());
        Assert.True(await Gone(pid));
        Assert.True(r.Value.Duration < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Secrets_are_scrubbed_from_environment()
    {
        if (!Unix) return;
        using var d = new TestDir();
        System.Environment.SetEnvironmentVariable("ASS_TEST_X", "1");
        System.Environment.SetEnvironmentVariable("FOO_API_KEY", "k");
        System.Environment.SetEnvironmentVariable("GH_TOKEN", "t");
        System.Environment.SetEnvironmentVariable("ASS_TEST_KEEP_ME", "visible");
        try
        {
            var r = await Runner(d).RunAsync(new ShellRequest("env"), default);
            Assert.DoesNotContain("ASS_TEST_X", r.Value.Output);
            Assert.DoesNotContain("FOO_API_KEY", r.Value.Output);
            Assert.DoesNotContain("GH_TOKEN", r.Value.Output);
            Assert.Contains("PATH=", r.Value.Output);
        }
        finally
        {
            foreach (var n in new[] { "ASS_TEST_X", "FOO_API_KEY", "GH_TOKEN", "ASS_TEST_KEEP_ME" }) System.Environment.SetEnvironmentVariable(n, null);
        }
    }

    [Theory]
    [InlineData("ASS_API_KEY", true)]
    [InlineData("ANTHROPIC_API_KEY", true)]
    [InlineData("GITHUB_TOKEN", true)]
    [InlineData("AWS_SECRET_ACCESS_KEY", true)]
    [InlineData("PATH", false)]
    [InlineData("HOME", false)]
    [InlineData("CLASS_PATH", false)]
    public void Secret_variable_detection(string name, bool secret) => Assert.Equal(secret, ShellRunner.IsSecretVariable(name));

    [Fact]
    public async Task Stdin_is_closed_so_reading_commands_do_not_hang()
    {
        if (!Unix) return;
        using var d = new TestDir();
        var r = await Runner(d).RunAsync(new ShellRequest("cat; echo done", Timeout: TimeSpan.FromSeconds(10)), default);
        Assert.False(r.Value.TimedOut);
        Assert.Contains("done", r.Value.Output);
    }

    internal static async Task<bool> Gone(int pid)
    {
        for (var i = 0; i < 30; i++)
        {
            var stat = $"/proc/{pid}/stat";
            if (!Directory.Exists($"/proc/{pid}")) return true;
            try { if (File.ReadAllText(stat).Contains(") Z")) return true; } catch (IOException) { return true; }
            await Task.Delay(100);
        }
        return false;
    }
}
