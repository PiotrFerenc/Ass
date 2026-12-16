namespace Ass.Infrastructure.Git.Tests;

public class CheckpointServiceTests
{
    private static async Task<TestRepo> NewRepoAsync()
    {
        var r = new TestRepo();
        r.Write(".gitignore", "bin/\n*.log\n");
        r.Write("a.txt", "a1");
        r.Write("src/deep/x/b.txt", "b1");
        r.Write("gone.txt", "will be deleted");
        r.WriteBytes("img/pic.bin", [0, 1, 2, 255, 254, 0, 7]);
        await r.Git.InitAsync(default);
        return r;
    }

    [Fact]
    public async Task RoundTrip_RestoresModifiedDeletedBinaryAndRemovesNew_KeepsIgnored()
    {
        using var r = await NewRepoAsync();
        r.Write("untracked-before.txt", "u");
        r.Write("bin/keep.dll", "ignored");
        var cp = (await r.Checkpoints.CreateAsync("before turn", default)).Value;

        r.Write("a.txt", "changed");
        r.WriteBytes("img/pic.bin", [9, 9, 9, 0]);
        File.Delete(r.Path_("gone.txt"));
        File.Delete(r.Path_("untracked-before.txt"));
        r.Write("new/nested/dir/c.txt", "new");
        r.Write("src/deep/x/extra.txt", "new");
        r.Write("run.log", "ignored log");
        r.Write("bin/other.dll", "ignored2");

        var res = await r.Checkpoints.RestoreAsync(cp.Id, default);
        Assert.True(res.IsSuccess, res.Error?.ToString());

        Assert.Equal("a1", r.Read("a.txt"));
        Assert.Equal("will be deleted", r.Read("gone.txt"));
        Assert.Equal("u", r.Read("untracked-before.txt"));
        Assert.Equal(new byte[] { 0, 1, 2, 255, 254, 0, 7 }, File.ReadAllBytes(r.Path_("img/pic.bin")));
        Assert.False(r.Exists("new/nested/dir/c.txt"));
        Assert.False(Directory.Exists(r.Path_("new")));
        Assert.False(r.Exists("src/deep/x/extra.txt"));
        Assert.Equal("b1", r.Read("src/deep/x/b.txt"));
        // ignored files untouched
        Assert.Equal("ignored", r.Read("bin/keep.dll"));
        Assert.Equal("ignored2", r.Read("bin/other.dll"));
        Assert.Equal("ignored log", r.Read("run.log"));
        Assert.True(Directory.Exists(r.Path_(".git")));
    }

    [Fact]
    public async Task Create_DoesNotTouchBranchIndexOrStash()
    {
        using var r = await NewRepoAsync();
        r.Write("a.txt", "modified");
        r.Write("staged.txt", "s"); r.Run("add", "staged.txt");
        r.Write("untracked.txt", "u");

        var head = r.Run("rev-parse", "HEAD");
        var branch = r.Run("symbolic-ref", "HEAD");
        var indexBytes = File.ReadAllBytes(Path.Combine(r.Root, ".git", "index"));
        var status = r.Run("status", "--porcelain=v2");
        var branches = r.Run("branch", "--list");
        var stash = r.Run("stash", "list");

        var cp = await r.Checkpoints.CreateAsync("c", default);
        Assert.True(cp.IsSuccess, cp.Error?.ToString());

        Assert.Equal(head, r.Run("rev-parse", "HEAD"));
        Assert.Equal(branch, r.Run("symbolic-ref", "HEAD"));
        Assert.Equal(indexBytes, File.ReadAllBytes(Path.Combine(r.Root, ".git", "index")));
        Assert.Equal(status, r.Run("status", "--porcelain=v2"));
        Assert.Equal(branches, r.Run("branch", "--list"));
        Assert.Equal(stash, r.Run("stash", "list"));
        Assert.Contains("refs/ass/checkpoints/" + cp.Value.Id, r.Run("for-each-ref", "refs/ass/checkpoints/"));
        Assert.Empty(Directory.GetFiles(Path.Combine(r.Root, ".git"), "ass-index-*"));
        // working tree untouched
        Assert.Equal("modified", r.Read("a.txt"));
        Assert.True(r.Exists("untracked.txt"));
    }

    [Fact]
    public async Task Create_SnapshotContainsUntrackedButNotIgnored()
    {
        using var r = await NewRepoAsync();
        r.Write("untracked.txt", "u");
        r.Write("bin/x.dll", "i");
        var cp = (await r.Checkpoints.CreateAsync("c", default)).Value;
        var files = r.Run("ls-tree", "-r", "--name-only", "refs/ass/checkpoints/" + cp.Id).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("untracked.txt", files);
        Assert.DoesNotContain("bin/x.dll", files);
    }

    [Fact]
    public async Task List_ReturnsNewestFirstWithLabels()
    {
        using var r = await NewRepoAsync();
        var c1 = (await r.Checkpoints.CreateAsync("first", default)).Value;
        await Task.Delay(5);
        var c2 = (await r.Checkpoints.CreateAsync("second\nmultiline", default)).Value;
        var list = (await r.Checkpoints.ListAsync(default)).Value;
        Assert.Equal([c2.Id, c1.Id], list.Select(c => c.Id).ToArray());
        Assert.Equal("second", list[0].Label);
        Assert.Equal("first", list[1].Label);
        Assert.True(list[0].CreatedAt > DateTimeOffset.UtcNow.AddMinutes(-5));
    }

    [Fact]
    public async Task Restore_WorksAfterHeadMovedAndBranchSwitched()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        r.Write("a.txt", "1");
        r.Run("add", "-A"); r.Run("commit", "-qm", "c1");
        r.Write("a.txt", "2");
        var cp = (await r.Checkpoints.CreateAsync("at v2", default)).Value;

        r.Run("commit", "-qam", "c2");
        r.Run("checkout", "-qb", "other");
        r.Write("a.txt", "3"); r.Write("extra.txt", "e");
        r.Run("add", "-A"); r.Run("commit", "-qm", "c3");
        var head = r.Run("rev-parse", "HEAD");

        var res = await r.Checkpoints.RestoreAsync(cp.Id, default);
        Assert.True(res.IsSuccess, res.Error?.ToString());
        Assert.Equal("2", r.Read("a.txt"));
        Assert.False(r.Exists("extra.txt"));
        Assert.Equal(head, r.Run("rev-parse", "HEAD")); // history untouched
    }

    [Fact]
    public async Task Restore_TypeChangeFileToDirectory()
    {
        using var r = await NewRepoAsync();
        r.Write("thing", "file");
        var cp = (await r.Checkpoints.CreateAsync("c", default)).Value;
        File.Delete(r.Path_("thing"));
        r.Write("thing/inner.txt", "dir now");
        Assert.True((await r.Checkpoints.RestoreAsync(cp.Id, default)).IsSuccess);
        Assert.Equal("file", r.Read("thing"));
    }

    [Fact]
    public async Task Restore_UnknownOrInvalidId_Fails()
    {
        using var r = await NewRepoAsync();
        Assert.Equal("checkpoint.not_found", (await r.Checkpoints.RestoreAsync("nope", default)).Error!.Code);
        Assert.Equal("checkpoint.invalid_id", (await r.Checkpoints.RestoreAsync("../../heads/master", default)).Error!.Code);
        Assert.Equal("checkpoint.invalid_id", (await r.Checkpoints.RestoreAsync("--all", default)).Error!.Code);
    }

    [Fact]
    public async Task Restore_PartialFailure_ReportsWhatHappened()
    {
        if (OperatingSystem.IsWindows()) return;
        using var r = await NewRepoAsync();
        var cp = (await r.Checkpoints.CreateAsync("c", default)).Value;
        r.Write("a.txt", "changed");
        r.Write("locked/new.txt", "n");
        var dir = r.Path_("locked");
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            if (Environment.UserName == "root") return; // root ignores permissions
            var res = await r.Checkpoints.RestoreAsync(cp.Id, default);
            Assert.True(res.IsSuccess);
            Assert.NotEmpty(res.Value.Errors);
            Assert.Contains(res.Value.Errors, e => e.Contains("locked/new.txt"));
            Assert.Equal("a1", r.Read("a.txt")); // the rest was still restored
        }
        finally { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    [Fact]
    public async Task ConcurrentCalls_AreSerialised()
    {
        using var r = await NewRepoAsync();
        var tasks = Enumerable.Range(0, 12).Select(i => i % 4 == 3
            ? Task.Run(async () => (await r.Git.StatusAsync(default)).IsSuccess)
            : Task.Run(async () => (await r.Checkpoints.CreateAsync("c" + i, default)).IsSuccess)).ToArray();
        Assert.All(await Task.WhenAll(tasks), Assert.True);
        var list = (await r.Checkpoints.ListAsync(default)).Value;
        Assert.Equal(9, list.Count);
        Assert.Equal(9, list.Select(c => c.Id).Distinct().Count());
        Assert.Empty(Directory.GetFiles(Path.Combine(r.Root, ".git"), "ass-index-*"));
    }
}
