namespace Ass.Infrastructure.Git.Tests;

public class GitServiceTests
{
    [Fact]
    public async Task IsRepository_FalseThenTrueAfterInit()
    {
        using var r = new TestRepo();
        Assert.False(await r.Git.IsRepositoryAsync(default));
        r.Write("a.txt", "x");
        Assert.True((await r.Git.InitAsync(default)).IsSuccess);
        Assert.True(await r.Git.IsRepositoryAsync(default));
    }

    [Fact]
    public async Task Init_CreatesBaselineWithoutConfiguredIdentity_RespectsGitignore()
    {
        using var r = new TestRepo();
        r.Write("src/a.cs", "class A {}");
        r.Write(".gitignore", "bin/\n");
        r.Write("bin/out.dll", "x");
        var res = await r.Git.InitAsync(default);
        Assert.True(res.IsSuccess, res.Error?.ToString());
        var files = r.Run("ls-tree", "-r", "--name-only", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("src/a.cs", files);
        Assert.Contains(".gitignore", files);
        Assert.DoesNotContain("bin/out.dll", files);
        Assert.Equal("Ass baseline", r.Run("log", "-1", "--format=%s").Trim());
        Assert.Empty((await r.Git.StatusAsync(default)).Value.Entries);
    }

    [Fact]
    public async Task Init_ExcludesSecretsWithoutTouchingGitignore()
    {
        using var r = new TestRepo();
        r.Write(".gitignore", "bin/\n");
        r.Write("ok.cs", "class A {}");
        r.Write(".env", "A=1");
        r.Write(".env.example", "A=");
        r.Write("keys/server.pem", "x");
        r.Write("id_rsa", "x");
        r.Write("src/appsettings.json", "{ \"Service\": { \"ApiKey\": \"sk-abcdef123456\" } }");
        r.Write("src/appsettings.Clean.json", "{ \"Logging\": { \"Level\": \"Info\" } }");
        r.Write("cfg/key.yml", "x: 1\n-----BEGIN RSA PRIVATE KEY-----\nabc\n");
        var init = await r.Git.InitAsync(default);
        Assert.True(init.IsSuccess);
        Assert.False(init.Value.AlreadyRepository);
        Assert.False(string.IsNullOrEmpty(init.Value.BaselineCommit));

        var files = r.Run("ls-tree", "-r", "--name-only", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("ok.cs", files);
        Assert.Contains(".env.example", files);
        Assert.Contains("src/appsettings.Clean.json", files);
        foreach (var s in new[] { ".env", "keys/server.pem", "id_rsa", "src/appsettings.json", "cfg/key.yml" })
        {
            Assert.DoesNotContain(s, files);
            Assert.Contains(s, init.Value.ExcludedSecretFiles);
        }
        Assert.Equal("bin/\n", r.Read(".gitignore"));
        // Excluded secrets stay invisible to status (they are in info/exclude).
        Assert.Empty((await r.Git.StatusAsync(default)).Value.Entries);
    }

    [Fact]
    public async Task Init_OnExistingRepoWithHistory_IsNoOp()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        r.Write("a.txt", "1");
        r.Run("add", "-A"); r.Run("commit", "-qm", "first");
        r.Write("b.txt", "2");
        Assert.True((await r.Git.InitAsync(default)).IsSuccess);
        Assert.Equal("1", r.Run("rev-list", "--count", "HEAD").Trim());
    }

    [Fact]
    public async Task Status_ParsesModifiedUntrackedDeletedAndRenamed()
    {
        using var r = new TestRepo();
        r.Write("mod.txt", "1"); r.Write("del.txt", "2");
        r.Write("old name.txt", "this is a long enough content to detect rename\nline2\nline3\n");
        r.Write("keep.txt", "k");
        await r.Git.InitAsync(default);

        r.Write("mod.txt", "changed");
        File.Delete(r.Path_("del.txt"));
        r.Run("mv", "old name.txt", "new name.txt");
        r.Write("dir/new.txt", "n");

        var st = (await r.Git.StatusAsync(default)).Value;
        Assert.NotNull(st.Branch);
        var map = st.Entries.ToDictionary(e => e.Path, e => e.Status);
        Assert.Equal(" M", map["mod.txt"]);
        Assert.Equal(" D", map["del.txt"]);
        Assert.Equal("R ", map["new name.txt"]);
        Assert.False(map.ContainsKey("old name.txt"));
        Assert.Equal("??", map["dir/new.txt"]);
    }

    [Fact]
    public async Task Diff_UnstagedAndStaged_AndRejectsOutsidePath()
    {
        using var r = new TestRepo();
        r.Write("a.txt", "one\n");
        await r.Git.InitAsync(default);
        r.Write("a.txt", "two\n");
        var d = await r.Git.DiffAsync("a.txt", false, default);
        Assert.Contains("+two", d.Value);
        Assert.Equal("", (await r.Git.DiffAsync(null, true, default)).Value);
        r.Run("add", "a.txt");
        Assert.Contains("+two", (await r.Git.DiffAsync(null, true, default)).Value);
        Assert.Equal("path.outside_root", (await r.Git.DiffAsync("../x", false, default)).Error!.Code);
        // option-looking path is treated as a path, not an option
        Assert.True((await r.Git.DiffAsync("--output=evil", false, default)).IsSuccess);
        Assert.False(File.Exists(r.Path_("evil")));
    }

    [Fact]
    public async Task DiffAll_ShowsStagedAndUnstagedChangesAgainstTheLastCommit()
    {
        using var r = new TestRepo();
        r.Write("staged.txt", "one\n");
        r.Write("unstaged.txt", "one\n");
        r.Write("both.txt", "one\n");
        await r.Git.InitAsync(default);
        Assert.Equal("", (await r.Git.DiffAllAsync(default)).Value);

        r.Write("staged.txt", "two\n");
        r.Write("both.txt", "two\n");
        r.Run("add", "staged.txt", "both.txt");
        r.Write("unstaged.txt", "two\n");
        r.Write("both.txt", "three\n");
        r.Write("untracked.txt", "new\n");

        var d = await r.Git.DiffAllAsync(default);
        Assert.True(d.IsSuccess, d.Error?.ToString());
        Assert.Contains("b/staged.txt", d.Value);
        Assert.Contains("b/unstaged.txt", d.Value);
        Assert.DoesNotContain("untracked.txt", d.Value);
        // A file changed in the index and again in the working tree appears once, as the commit will record it.
        Assert.Single(d.Value.Split('\n'), l => l.StartsWith("diff --git a/both.txt", StringComparison.Ordinal));
        Assert.Contains("+three", d.Value);
        Assert.DoesNotContain("-two", d.Value);
        // The same content as git's own diff against HEAD.
        Assert.Equal(r.Run("diff", "--no-color", "--no-ext-diff", "HEAD", "--"), d.Value);
    }

    [Fact]
    public async Task DiffAll_WithoutACommit_JoinsTheUnstagedAndTheStagedDiff()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        Assert.Equal("", (await r.Git.DiffAllAsync(default)).Value);   // nothing tracked yet, and no HEAD to compare with

        r.Write("a.txt", "one\n");
        r.Write("untracked.txt", "new\n");
        r.Run("add", "a.txt");
        r.Write("a.txt", "two\n");
        var d = await r.Git.DiffAllAsync(default);
        Assert.True(d.IsSuccess, d.Error?.ToString());
        Assert.Contains("+one", d.Value);                               // staged: the new file
        Assert.Contains("+two", d.Value);                               // unstaged: the edit on top of it
        Assert.DoesNotContain("untracked.txt", d.Value);
    }

    [Fact]
    public async Task Commit_AllAndExplicitPaths_ReturnsHash()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        r.Write("a.txt", "1"); r.Write("b.txt", "1");
        var h1 = await r.Git.CommitAsync("first", null, default);
        Assert.True(h1.IsSuccess, h1.Error?.ToString());
        Assert.Equal(r.Run("rev-parse", "HEAD").Trim(), h1.Value);

        r.Write("a.txt", "2"); r.Write("b.txt", "2"); r.Write("c.txt", "new");
        var h2 = await r.Git.CommitAsync("only a and c", ["a.txt", "c.txt"], default);
        Assert.True(h2.IsSuccess, h2.Error?.ToString());
        var committed = r.Run("show", "--name-only", "--format=", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(new[] { "a.txt", "c.txt" }, committed.Order().ToArray());
        Assert.Contains(" M", (await r.Git.StatusAsync(default)).Value.Entries.Single().Status);
        Assert.Equal("Tester", r.Run("log", "-1", "--format=%an").Trim());

        Assert.Equal("git.nothing_to_commit", (await r.Git.CommitAsync("x", ["a.txt"], default)).Error!.Code);
        Assert.Equal("path.outside_root", (await r.Git.CommitAsync("x", ["../a"], default)).Error!.Code);
        Assert.Equal("git.empty_message", (await r.Git.CommitAsync(" ", null, default)).Error!.Code);
    }

    [Fact]
    public async Task Commit_WithoutIdentity_UsesFallback()
    {
        using var r = new TestRepo();
        r.Write("a.txt", "1");
        await r.Git.InitAsync(default);
        r.Write("a.txt", "2");
        // Make sure the test environment has no identity: if the machine has one, this still passes.
        Assert.True((await r.Git.CommitAsync("m", null, default)).IsSuccess);
    }

    [Fact]
    public async Task CreateBranch_ValidAndInvalid()
    {
        using var r = new TestRepo();
        r.Write("a.txt", "1");
        await r.Git.InitAsync(default);
        Assert.True((await r.Git.CreateBranchAsync("feature/x", default)).IsSuccess);
        Assert.Equal("feature/x", (await r.Git.StatusAsync(default)).Value.Branch);
        Assert.Equal("git.invalid_branch", (await r.Git.CreateBranchAsync("-bad", default)).Error!.Code);
        Assert.Equal("git.invalid_branch", (await r.Git.CreateBranchAsync("a..b", default)).Error!.Code);
        Assert.False((await r.Git.CreateBranchAsync("feature/x", default)).IsSuccess);
    }
}
