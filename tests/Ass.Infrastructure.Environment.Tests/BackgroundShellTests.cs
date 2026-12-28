using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

public class BackgroundShellTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Output_is_read_in_steps_while_the_process_runs_and_stop_ends_its_children()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        using var shell = new BackgroundShell(d.Workspace());
        var p = shell.Start("sleep 300 & echo child $!; echo ready; wait", null).Value;

        var first = (await shell.ReadAsync(p.Id, Long, "READY", default)).Value;
        Assert.True(first.Process.Running);
        Assert.True(first.Found);
        var child = int.Parse(first.Text.Split('\n')[0].Split(' ')[1]);
        Assert.Equal("", (await shell.ReadAsync(p.Id, TimeSpan.Zero, null, default)).Value.Text);

        Assert.False((await shell.StopAsync(p.Id, default)).Value.Process.Running);
        Assert.True(await ShellRunnerTests.Gone(child), "child survived");
        Assert.False(Assert.Single(shell.List()).Running);
    }

    [Fact]
    public async Task Waiting_ends_with_the_process_and_reports_its_exit_code()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        using var shell = new BackgroundShell(d.Workspace());
        var p = shell.Start("echo no; exit 4", null).Value;
        var o = (await shell.ReadAsync(p.Id, Long, "never printed", default)).Value;
        Assert.Equal((false, 4, false), (o.Process.Running, o.Process.ExitCode, o.Found));
        Assert.Equal("no\n", o.Text);
    }

    [Fact]
    public async Task A_process_that_ignores_the_request_to_end_is_killed_on_dispose()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        var shell = new BackgroundShell(d.Workspace());
        var p = shell.Start("trap '' TERM; echo $$; while true; do sleep 1; done", null).Value;
        var pid = int.Parse((await shell.ReadAsync(p.Id, Long, "\n", default)).Value.Text.Trim());
        shell.Dispose();
        Assert.True(await ShellRunnerTests.Gone(pid), "process survived");
        Assert.Equal("process.closed", shell.Start("true", null).Error?.Code);
    }

    [Fact]
    public async Task Number_of_processes_directory_and_unread_output_are_limited()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        using var shell = new BackgroundShell(d.Workspace());
        Assert.Equal("path.outside_root", shell.Start("true", "../x").Error?.Code);
        Assert.Equal("process.not_found", (await shell.ReadAsync("p9", TimeSpan.Zero, null, default)).Error?.Code);
        var big = shell.Start("head -c 400000 /dev/zero | tr '\\0' 'a'; echo END; sleep 300", null).Value;
        var o = (await shell.ReadAsync(big.Id, Long, "END", default)).Value;
        Assert.Equal(400_004, o.SkippedChars + o.Text.Length);
        Assert.True(o.Text.Length <= BackgroundShell.MaxBufferChars);
        for (var i = 1; i < BackgroundShell.MaxRunning; i++) Assert.True(shell.Start("sleep 300", null).IsSuccess);
        Assert.Equal("process.too_many", shell.Start("sleep 300", null).Error?.Code);
    }
}
