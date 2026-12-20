using System.Diagnostics;
using Ass.Infrastructure.Git;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Infrastructure.Git.Tests;

public class GitCliTests
{
    private static GitCli Cli(TestRepo r, Action<GitOptions>? configure = null)
    {
        var o = new GitOptions { WorkingDirectory = r.Root };
        configure?.Invoke(o);
        return new GitCli(o);
    }

    [Fact]
    public void Defaults_AreGenerousButBounded()
    {
        var o = new GitOptions();
        Assert.Equal(TimeSpan.FromMinutes(5), o.CommandTimeout);
        Assert.Equal(64 * 1024 * 1024, o.MaxOutputChars);
    }

    [Fact]
    public async Task HungProcess_IsKilledAfterTheTimeout()
    {
        if (OperatingSystem.IsWindows()) return;
        using var r = new TestRepo();
        r.InitWithUser();
        var git = Cli(r, o => o.CommandTimeout = TimeSpan.FromMilliseconds(400));
        var sw = Stopwatch.StartNew();
        var res = await git.RunAsync(["-c", "alias.hang=!sleep 30", "hang"], default);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
        Assert.False(res.Ok);
        Assert.Equal(GitCli.TimeoutExitCode, res.ExitCode);
        Assert.Contains("timed out", res.Error);
    }

    [Fact]
    public async Task HungProcess_DoesNotHoldTheGate()
    {
        if (OperatingSystem.IsWindows()) return;
        using var r = new TestRepo(o => o.CommandTimeout = TimeSpan.FromMilliseconds(400));
        r.InitWithUser();
        r.Write("a.txt", "a");
        // A commit hook that never returns: the commit fails after the timeout and the next git call goes through.
        r.Write(".git/hooks/pre-commit", "#!/bin/sh\nsleep 30\n");
        File.SetUnixFileMode(r.Path_(".git/hooks/pre-commit"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var commit = await r.Git.CommitAsync("c", null, default);
        Assert.True(commit.IsFailure);
        Assert.Contains("timed out", commit.Error!.Message);
        File.Delete(r.Path_(".git/hooks/pre-commit"));
        Assert.True((await r.Git.StatusAsync(default)).IsSuccess);
    }

    [Fact]
    public async Task Output_IsBounded_AndTheCallFails()
    {
        if (OperatingSystem.IsWindows()) return;
        using var r = new TestRepo();
        r.InitWithUser();
        var git = Cli(r, o => o.MaxOutputChars = 10_000);
        var sw = Stopwatch.StartNew();
        var res = await git.RunAsync(["-c", "alias.flood=!yes 0123456789", "flood"], default); // endless output
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
        Assert.Equal(GitCli.OutputLimitExitCode, res.ExitCode);
        Assert.Equal("", res.Stdout);
        Assert.Contains("10000", res.Error);

        // Output under the limit is returned whole.
        var small = await git.RunAsync(["-c", "alias.say=!echo hello", "say"], default);
        Assert.True(small.Ok);
        Assert.Equal("hello", small.Stdout.Trim());
    }

    [Fact]
    public async Task StandardInput_IsClosed_SoGitNeverWaitsForTheConsole()
    {
        if (OperatingSystem.IsWindows()) return;
        using var r = new TestRepo();
        r.InitWithUser();
        var git = Cli(r, o => o.CommandTimeout = TimeSpan.FromSeconds(20));
        var res = await git.RunAsync(["-c", "alias.slurp=!cat", "slurp"], default); // would block on an inherited terminal
        Assert.True(res.Ok, res.Error);
        Assert.Equal("", res.Stdout);
        var fed = await git.RunAsync(["-c", "alias.slurp=!cat", "slurp"], default, stdin: "given");
        Assert.Equal("given", fed.Stdout);
    }

    [Fact]
    public async Task Cancellation_StillThrows()
    {
        if (OperatingSystem.IsWindows()) return;
        using var r = new TestRepo();
        r.InitWithUser();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Cli(r).RunAsync(["-c", "alias.hang=!sleep 30", "hang"], cts.Token));
    }

    [Fact]
    public async Task GitDirAndExcludePath_AreCached_AndFollowInit()
    {
        using var r = new TestRepo();
        var git = r.Services.GetRequiredService<GitCli>();
        Assert.Null(await git.AbsoluteGitDirAsync(default));       // not a repository yet: nothing is cached
        Assert.Null(await git.InfoExcludePathAsync(default));
        r.InitWithUser();
        var dir = await git.AbsoluteGitDirAsync(default);
        Assert.Equal(Path.Combine(Path.GetFullPath(r.Root), ".git"), dir);
        Assert.Equal(Path.Combine(dir!, "info", "exclude"), await git.InfoExcludePathAsync(default));

        Assert.Equal(dir, await git.AbsoluteGitDirAsync(default));

        // The cache does not outlive the repository.
        Directory.Delete(dir!, true);
        Assert.Null(await git.AbsoluteGitDirAsync(default));
        Assert.Null(await git.InfoExcludePathAsync(default));
    }

    [Fact]
    public async Task ExcludeLines_AreRestoredWhenRemovedByHand_AndCoverAgentState()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        r.Write("a.txt", "a");
        r.Write(".ass/state/lesson-usage.json", "{}");
        r.Write(".ass/lessons/x.md", "lesson");
        await r.Checkpoints.CreateAsync("one", default);
        var exclude = r.Path_(".git/info/exclude");
        Assert.Contains("**/.ass/state/", File.ReadAllText(exclude));

        File.WriteAllText(exclude, "# emptied by hand\n");
        r.Write("a.txt", "b");
        var cp = (await r.Checkpoints.CreateAsync("two", default)).Value;
        Assert.Contains("**/.ass/sessions/", File.ReadAllText(exclude));
        var files = r.Run("ls-tree", "-r", "--name-only", "refs/ass/checkpoints/" + cp.Id);
        Assert.DoesNotContain(".ass/state", files);
        Assert.Contains(".ass/lessons/x.md", files); // lessons themselves stay versionable
    }
}
