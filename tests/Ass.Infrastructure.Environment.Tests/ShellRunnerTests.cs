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
        Assert.Equal(2048, r.Value.Output.Length);
        Assert.Equal(0, r.Value.ExitCode);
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

    private static async Task<bool> Gone(int pid)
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
