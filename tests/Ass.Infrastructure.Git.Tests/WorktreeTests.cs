using System.Diagnostics;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Infrastructure.Git.Tests;

public class WorktreeTests
{
    /// <summary>
    /// A repository "App" inside its own temporary directory, so the default worktrees directory ("App.worktrees" beside it) and
    /// everything else the tests create outside the repository is removed with it.
    /// </summary>
    private sealed class Sandbox : IDisposable
    {
        public string Dir { get; } = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "ass-wt-" + Guid.NewGuid().ToString("N")));
        public TestRepo Repo { get; }
        public IGitService Git => Repo.Git;
        public string Worktrees => Path.Combine(Dir, "App.worktrees");
        public string First { get; }

        public Sandbox(Action<GitOptions>? configure = null, string solutionSubdirectory = "")
        {
            var top = Path.Combine(Dir, "App");
            Directory.CreateDirectory(Path.Combine(top, solutionSubdirectory));
            Run(top, "init", "-q", "-b", "main");
            Run(top, "config", "user.name", "Tester");
            Run(top, "config", "user.email", "t@example.com");
            Run(top, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(top, "a.txt"), "one\n");
            if (solutionSubdirectory.Length > 0) File.WriteAllText(Path.Combine(top, solutionSubdirectory, "App.sln"), "sln\n");
            Run(top, "add", "-A");
            Run(top, "commit", "-q", "-m", "first");
            First = Run(top, "rev-parse", "HEAD").Trim();
            Repo = new TestRepo(configure, Path.Combine(top, solutionSubdirectory));
        }

        public string Top => Path.Combine(Dir, "App");
        public string Path_(string name) => Path.Combine(Worktrees, name);

        public string SecondCommit()
        {
            File.WriteAllText(Path.Combine(Top, "a.txt"), "two\n");
            Run(Top, "commit", "-q", "-am", "second");
            return Run(Top, "rev-parse", "HEAD").Trim();
        }

        public static string Run(string cwd, params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd();
            var e = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {e}");
            return o;
        }

        public string Branch(string dir) => Run(dir, "rev-parse", "--abbrev-ref", "HEAD").Trim();
        public string Head(string dir) => Run(dir, "rev-parse", "HEAD").Trim();
        public string[] Branches() => Run(Top, "branch", "--format=%(refname:short)").Split('\n', StringSplitOptions.RemoveEmptyEntries);

        public void Dispose()
        {
            Repo.Dispose();
            try
            {
                foreach (var f in Directory.EnumerateFileSystemEntries(Dir, "*", SearchOption.AllDirectories))
                    try { if (new FileInfo(f).LinkTarget is null) File.SetAttributes(f, FileAttributes.Normal); } catch { }
                Directory.Delete(Dir, true);
            }
            catch { }
        }
    }

    // ---- add ----

    [Fact]
    public async Task Add_creates_a_new_branch_in_the_sibling_worktrees_directory()
    {
        using var s = new Sandbox();
        var r = await s.Git.AddWorktreeAsync("feat", null, null, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(s.Path_("feat"), r.Value.Path);
        Assert.Equal(r.Value.Path, r.Value.StartDirectory);
        Assert.Equal("feat", r.Value.Branch);
        Assert.True(r.Value.BranchCreated);
        Assert.Equal("HEAD", r.Value.Base);
        Assert.True(File.Exists(Path.Combine(r.Value.Path, "a.txt")));
        Assert.Equal("feat", s.Branch(r.Value.Path));
        // The current working tree is untouched: same branch, nothing new in it.
        Assert.Equal("main", s.Branch(s.Top));
        Assert.Empty((await s.Git.StatusAsync(default)).Value.Entries);
        Assert.False(Directory.Exists(Path.Combine(s.Top, "feat")));
    }

    [Fact]
    public async Task Add_checks_out_an_existing_branch_without_creating_one()
    {
        using var s = new Sandbox();
        Sandbox.Run(s.Top, "branch", "release/1");
        var r = await s.Git.AddWorktreeAsync("rel", "release/1", null, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal("release/1", r.Value.Branch);
        Assert.False(r.Value.BranchCreated);
        Assert.Null(r.Value.Base);
        Assert.Equal("release/1", s.Branch(s.Path_("rel")));
        Assert.DoesNotContain("rel", s.Branches());
    }

    [Fact]
    public async Task Add_starts_the_new_branch_at_the_given_base()
    {
        using var s = new Sandbox();
        var second = s.SecondCommit();
        Sandbox.Run(s.Top, "tag", "v1", s.First);

        var byTag = await s.Git.AddWorktreeAsync("old", null, "v1", default);
        Assert.True(byTag.IsSuccess, byTag.Error?.ToString());
        Assert.Equal("v1", byTag.Value.Base);
        Assert.Equal(s.First, s.Head(s.Path_("old")));
        Assert.Equal("old", s.Branch(s.Path_("old")));

        var bySha = await s.Git.AddWorktreeAsync("old2", null, s.First, default);
        Assert.Equal(s.First, s.Head(s.Path_("old2")));
        Assert.Equal(second, s.Head((await s.Git.AddWorktreeAsync("new", null, null, default)).Value.Path));
        Assert.True(bySha.IsSuccess);
    }

    [Fact]
    public async Task Add_reports_missing_branch_missing_base_and_taken_branch_name()
    {
        using var s = new Sandbox();
        Assert.Equal("git.branch_not_found", (await s.Git.AddWorktreeAsync("x", "nope", null, default)).Error!.Code);
        Assert.Equal("git.base_not_found", (await s.Git.AddWorktreeAsync("x", null, "nope", default)).Error!.Code);
        // A tag is not a local branch: "branch" must not silently give a detached HEAD.
        Sandbox.Run(s.Top, "tag", "v1");
        Assert.Equal("git.branch_not_found", (await s.Git.AddWorktreeAsync("x", "v1", null, default)).Error!.Code);

        Sandbox.Run(s.Top, "branch", "taken");
        var taken = await s.Git.AddWorktreeAsync("taken", null, null, default);
        Assert.Equal("git.worktree_add_failed", taken.Error!.Code);
        Assert.Contains("already exists", taken.Error.Message);
        Assert.Contains("branch='taken'", taken.Error.Message);

        // Checked out in the main worktree already: git refuses, the message is passed on.
        var busy = await s.Git.AddWorktreeAsync("m", "main", null, default);
        Assert.Equal("git.worktree_add_failed", busy.Error!.Code);
        Assert.Contains("main", busy.Error.Message);

        // Nothing is left behind by the failures.
        Assert.False(Directory.Exists(s.Worktrees));
    }

    [Theory]
    [InlineData("--force")]
    [InlineData("-b")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a b")]
    [InlineData("a\nb")]
    [InlineData("..")]
    [InlineData("")]
    public async Task Service_itself_rejects_names_that_could_be_options_or_paths(string name)
    {
        using var s = new Sandbox();
        Assert.Equal("validation.invalid", (await s.Git.AddWorktreeAsync(name, null, null, default)).Error!.Code);
        Assert.Equal("validation.invalid", (await s.Git.RemoveWorktreeAsync(name, true, default)).Error!.Code);
        Assert.False(Directory.Exists(s.Worktrees));
        Assert.Single(Directory.GetFileSystemEntries(s.Dir));   // only the repository
        Assert.Equal(["main"], s.Branches());
    }

    [Theory]
    [InlineData("--force")]
    [InlineData("--detach")]
    [InlineData("-f")]
    [InlineData("HEAD --force")]
    [InlineData("HEAD~1")]
    [InlineData("a..b")]
    public async Task Service_itself_rejects_refs_that_could_be_options(string value)
    {
        using var s = new Sandbox();
        Assert.Equal("validation.invalid", (await s.Git.AddWorktreeAsync("x", value, null, default)).Error!.Code);
        Assert.Equal("validation.invalid", (await s.Git.AddWorktreeAsync("x", null, value, default)).Error!.Code);
        Assert.False(Directory.Exists(s.Worktrees));
    }

    [Fact]
    public async Task Add_rejects_branch_together_with_base()
    {
        using var s = new Sandbox();
        Assert.Equal("git.invalid_worktree", (await s.Git.AddWorktreeAsync("x", "main", "HEAD", default)).Error!.Code);
    }

    [Fact]
    public async Task Add_refuses_when_the_target_already_exists()
    {
        using var s = new Sandbox();
        Directory.CreateDirectory(s.Path_("dir"));
        File.WriteAllText(s.Path_("file"), "x");
        File.CreateSymbolicLink(s.Path_("dangling"), Path.Combine(s.Dir, "nowhere"));
        // A link into the repository: following it would put the worktree inside the workspace.
        Directory.CreateSymbolicLink(s.Path_("inside"), s.Top);

        foreach (var name in new[] { "dir", "file", "dangling", "inside" })
        {
            var r = await s.Git.AddWorktreeAsync(name, null, null, default);
            Assert.Equal("git.worktree_exists", r.Error!.Code);
        }
        Assert.Equal(["main"], s.Branches());
        Assert.Empty(Directory.GetFileSystemEntries(s.Path_("dir")));

        Assert.True((await s.Git.AddWorktreeAsync("feat", null, null, default)).IsSuccess);
        Assert.Equal("git.worktree_exists", (await s.Git.AddWorktreeAsync("feat", null, null, default)).Error!.Code);
    }

    [Fact]
    public async Task Monorepo_worktree_holds_the_whole_repository_and_names_the_same_subdirectory()
    {
        using var s = new Sandbox(solutionSubdirectory: Path.Combine("src", "Sol"));
        var r = await s.Git.AddWorktreeAsync("feat", null, null, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        // Named after the repository's top-level directory, not after the solution directory.
        Assert.Equal(s.Path_("feat"), r.Value.Path);
        Assert.Equal(Path.Combine(s.Path_("feat"), "src", "Sol"), r.Value.StartDirectory);
        Assert.True(File.Exists(Path.Combine(r.Value.Path, "a.txt")));
        Assert.True(File.Exists(Path.Combine(r.Value.StartDirectory, "App.sln")));

        var list = await s.Git.ListWorktreesAsync(default);
        Assert.Equal("feat", list.Value.Worktrees.Single(w => !w.IsMain).ManagedName);
        Assert.True((await s.Git.RemoveWorktreeAsync("feat", false, default)).IsSuccess);
    }

    [Fact]
    public async Task Outside_a_repository_every_operation_fails_with_gits_message()
    {
        using var r = new TestRepo();
        foreach (var error in new[]
        {
            (await r.Git.ListWorktreesAsync(default)).Error, (await r.Git.AddWorktreeAsync("feat", null, null, default)).Error,
            (await r.Git.RemoveWorktreeAsync("feat", false, default)).Error,
        })
        {
            Assert.Equal("git.worktree_failed", error!.Code);
            Assert.Contains("not a git repository", error.Message);
        }
        // The same text the other git tools give.
        Assert.Contains("not a git repository", (await r.Git.StatusAsync(default)).Error!.Message);
        Assert.False(Directory.Exists(r.Root + ".worktrees"));
    }

    // ---- list ----

    [Fact]
    public async Task List_marks_main_managed_foreign_locked_and_detached_worktrees()
    {
        using var s = new Sandbox();
        Assert.True((await s.Git.AddWorktreeAsync("feat", null, null, default)).IsSuccess);
        var foreign = Path.Combine(s.Dir, "elsewhere");
        Sandbox.Run(s.Top, "worktree", "add", "-q", "--detach", foreign);
        Sandbox.Run(s.Top, "worktree", "lock", foreign);
        // Below the managed directory but not directly in it: not managed.
        Sandbox.Run(s.Top, "worktree", "add", "-q", "-b", "deep", Path.Combine(s.Worktrees, "group", "deep"));

        var list = await s.Git.ListWorktreesAsync(default);
        Assert.True(list.IsSuccess, list.Error?.ToString());
        Assert.Equal(s.Worktrees, list.Value.ManagedDirectory);
        Assert.Equal(4, list.Value.Worktrees.Count);

        var main = list.Value.Worktrees[0];
        Assert.True(main.IsMain);
        Assert.Equal(s.Top, main.Path);
        Assert.Equal("main", main.Branch);
        Assert.Null(main.ManagedName);

        var feat = list.Value.Worktrees.Single(w => w.Branch == "feat");
        Assert.Equal("feat", feat.ManagedName);
        Assert.Equal(s.Path_("feat"), feat.Path);
        Assert.False(feat.IsMain || feat.IsLocked || feat.IsPrunable);

        var other = list.Value.Worktrees.Single(w => w.Path == foreign);
        Assert.Null(other.Branch);
        Assert.Equal(s.First, other.Head);
        Assert.True(other.IsLocked);
        Assert.Null(other.ManagedName);

        Assert.Null(list.Value.Worktrees.Single(w => w.Branch == "deep").ManagedName);

        Directory.Delete(s.Path_("feat"), true);
        Assert.True((await s.Git.ListWorktreesAsync(default)).Value.Worktrees.Single(w => w.Branch == "feat").IsPrunable);
    }

    [Fact]
    public void Parser_reads_porcelain_records()
    {
        var entries = WorktreeParser.Parse(
            "worktree /r\nHEAD aaa\nbranch refs/heads/main\n\n" +
            "worktree /r.worktrees/a b\nHEAD bbb\ndetached\nlocked needs it\n\n" +
            "worktree /gone\nHEAD ccc\nbranch refs/heads/feature/x\nprunable gitdir file points to non-existent location\n\n" +
            "worktree /bare.git\nbare\n");
        Assert.Equal(4, entries.Count);
        Assert.Equal(new WorktreeEntry("/r", "aaa", "main", false, false, false), entries[0]);
        Assert.Equal(new WorktreeEntry("/r.worktrees/a b", "bbb", null, false, true, false), entries[1]);
        Assert.Equal(new WorktreeEntry("/gone", "ccc", "feature/x", false, false, true), entries[2]);
        Assert.Equal(new WorktreeEntry("/bare.git", null, null, true, false, false), entries[3]);
        Assert.Empty(WorktreeParser.Parse(""));
    }

    // ---- remove ----

    [Fact]
    public async Task Remove_deletes_the_worktree_and_keeps_the_branch()
    {
        using var s = new Sandbox();
        await s.Git.AddWorktreeAsync("feat", null, null, default);
        var r = await s.Git.RemoveWorktreeAsync("feat", false, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(s.Path_("feat"), r.Value.Path);
        Assert.Equal("feat", r.Value.Branch);
        Assert.False(Directory.Exists(s.Path_("feat")));
        Assert.Contains("feat", s.Branches());
        Assert.Single((await s.Git.ListWorktreesAsync(default)).Value.Worktrees);

        // The kept branch can be opened again by name.
        Assert.True((await s.Git.AddWorktreeAsync("again", "feat", null, default)).IsSuccess);
    }

    [Theory]
    [InlineData("untracked.txt")]
    [InlineData("a.txt")]
    public async Task Remove_is_refused_while_the_worktree_has_changes_and_discard_changes_overrides(string changedFile)
    {
        using var s = new Sandbox();
        await s.Git.AddWorktreeAsync("feat", null, null, default);
        File.WriteAllText(Path.Combine(s.Path_("feat"), changedFile), "work in progress\n");

        var refused = await s.Git.RemoveWorktreeAsync("feat", false, default);
        Assert.Equal("git.worktree_dirty", refused.Error!.Code);
        Assert.Contains("uncommitted or untracked changes", refused.Error.Message);
        Assert.Contains("discard_changes", refused.Error.Message);
        Assert.Equal("work in progress\n", File.ReadAllText(Path.Combine(s.Path_("feat"), changedFile)));

        var forced = await s.Git.RemoveWorktreeAsync("feat", true, default);
        Assert.True(forced.IsSuccess, forced.Error?.ToString());
        Assert.False(Directory.Exists(s.Path_("feat")));
        Assert.Contains("feat", s.Branches());
    }

    [Fact]
    public async Task Remove_refuses_everything_Ass_does_not_manage()
    {
        using var s = new Sandbox();
        await s.Git.AddWorktreeAsync("feat", null, null, default);
        var foreign = Path.Combine(s.Dir, "elsewhere");
        Sandbox.Run(s.Top, "worktree", "add", "-q", "-b", "elsewhere", foreign);
        // A link in the managed directory to a worktree outside it does not make that worktree managed.
        Directory.CreateSymbolicLink(s.Path_("linked"), foreign);
        // A plain directory in the managed directory is not a worktree of this repository.
        Directory.CreateDirectory(s.Path_("plain"));
        File.WriteAllText(Path.Combine(s.Path_("plain"), "keep.txt"), "x");
        // Another repository's worktree placed in the managed directory is not ours either.
        var otherRepo = Path.Combine(s.Dir, "Other");
        Directory.CreateDirectory(otherRepo);
        Sandbox.Run(otherRepo, "init", "-q");
        Sandbox.Run(otherRepo, "-c", "user.name=T", "-c", "user.email=t@e.x", "commit", "-q", "--allow-empty", "-m", "x");
        Sandbox.Run(otherRepo, "worktree", "add", "-q", "-b", "theirs", s.Path_("theirs"));

        foreach (var name in new[] { "elsewhere", "linked", "plain", "theirs", "nope", "App", "main" })
        {
            var r = await s.Git.RemoveWorktreeAsync(name, true, default);
            Assert.Equal("git.worktree_not_managed", r.Error!.Code);
        }
        Assert.True(Directory.Exists(foreign));
        Assert.True(File.Exists(Path.Combine(s.Path_("plain"), "keep.txt")));
        Assert.True(Directory.Exists(s.Path_("theirs")));
        Assert.True(File.Exists(Path.Combine(s.Top, "a.txt")));
        Assert.Equal(3, (await s.Git.ListWorktreesAsync(default)).Value.Worktrees.Count);
    }

    [Fact]
    public async Task Locked_worktree_is_not_removed_even_with_discard_changes()
    {
        using var s = new Sandbox();
        await s.Git.AddWorktreeAsync("feat", null, null, default);
        Sandbox.Run(s.Top, "worktree", "lock", s.Path_("feat"));
        var r = await s.Git.RemoveWorktreeAsync("feat", true, default);
        Assert.Equal("git.worktree_remove_failed", r.Error!.Code);
        Assert.Contains("locked", r.Error.Message);
        Assert.True(Directory.Exists(s.Path_("feat")));
    }

    // ---- where worktrees live ----

    [Fact]
    public async Task A_session_inside_a_managed_worktree_uses_the_same_directory_and_cannot_remove_itself()
    {
        using var s = new Sandbox();
        await s.Git.AddWorktreeAsync("feat", null, null, default);
        using var inside = new ServiceCollection().AddGitInfrastructure(s.Path_("feat")).BuildServiceProvider();
        var git = inside.GetRequiredService<IGitService>();

        var list = await git.ListWorktreesAsync(default);
        Assert.Equal(s.Worktrees, list.Value.ManagedDirectory);
        Assert.Equal("feat", list.Value.Worktrees.Single(w => !w.IsMain).ManagedName);

        var second = await git.AddWorktreeAsync("second", null, null, default);
        Assert.Equal(s.Path_("second"), second.Value.Path);

        Assert.Equal("git.worktree_in_use", (await git.RemoveWorktreeAsync("feat", true, default)).Error!.Code);
        Assert.True(Directory.Exists(s.Path_("feat")));
        Assert.True((await git.RemoveWorktreeAsync("second", false, default)).IsSuccess);
    }

    [Fact]
    public async Task Configured_directory_replaces_the_default_one()
    {
        using var s = new Sandbox();
        var custom = Path.Combine(s.Dir, "trees");
        using var services = s.Repo.NewServices(o => o.WorktreesDirectory = custom);
        var git = services.GetRequiredService<IGitService>();

        var r = await git.AddWorktreeAsync("feat", null, null, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(Path.Combine(custom, "feat"), r.Value.Path);
        Assert.False(Directory.Exists(s.Worktrees));
        var list = await git.ListWorktreesAsync(default);
        Assert.Equal(custom, list.Value.ManagedDirectory);
        Assert.Equal("feat", list.Value.Worktrees[1].ManagedName);
        Assert.True((await git.RemoveWorktreeAsync("feat", false, default)).IsSuccess);
    }

    private sealed class Settings(AssSettings settings) : ISettingsProvider
    {
        public int Loads { get; private set; }
        public Task<AssSettings> LoadAsync(CancellationToken ct) { Loads++; return Task.FromResult(settings); }
        public Task RememberGitInitDeclinedAsync(string rootPath, CancellationToken ct) => throw new NotSupportedException();
        public Task SaveSettingAsync(string key, object? value, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>How Ass:WorktreesDirectory reaches the service in the program: from the settings provider, on first use, once.</summary>
    [Fact]
    public async Task Directory_comes_from_the_settings_provider_when_one_is_registered()
    {
        using var s = new Sandbox();
        var custom = Path.Combine(s.Dir, "from-settings");
        var settings = new Settings(new AssSettings { WorktreesDirectory = custom });
        using var services = new ServiceCollection().AddSingleton<ISettingsProvider>(settings).AddGitInfrastructure(s.Top).BuildServiceProvider();
        var git = services.GetRequiredService<IGitService>();
        Assert.True((await git.StatusAsync(default)).IsSuccess);
        Assert.Equal(0, settings.Loads);   // not read until a worktree operation needs it

        Assert.Equal(Path.Combine(custom, "feat"), (await git.AddWorktreeAsync("feat", null, null, default)).Value.Path);
        Assert.Equal(custom, (await git.ListWorktreesAsync(default)).Value.ManagedDirectory);
        Assert.Equal(1, settings.Loads);

        // A relative value is not a location Ass can rely on: the default is used.
        using var relative = new ServiceCollection().AddSingleton<ISettingsProvider>(new Settings(new AssSettings { WorktreesDirectory = "trees" }))
            .AddGitInfrastructure(s.Top).BuildServiceProvider();
        Assert.Equal(s.Worktrees, (await relative.GetRequiredService<IGitService>().ListWorktreesAsync(default)).Value.ManagedDirectory);
    }

    [Fact]
    public async Task A_worktrees_directory_inside_the_repository_is_refused()
    {
        using var s = new Sandbox();
        foreach (var inside in new[] { s.Top, Path.Combine(s.Top, "trees"), Path.Combine(s.Top, ".git", "trees") })
        {
            using var services = s.Repo.NewServices(o => o.WorktreesDirectory = inside);
            var git = services.GetRequiredService<IGitService>();
            Assert.Equal("git.worktree_directory_inside_repository", (await git.AddWorktreeAsync("feat", null, null, default)).Error!.Code);
            Assert.Equal("git.worktree_directory_inside_repository", (await git.RemoveWorktreeAsync("feat", false, default)).Error!.Code);
            var list = await git.ListWorktreesAsync(default);
            Assert.True(list.IsSuccess);
            Assert.Null(list.Value.ManagedDirectory);
        }
        // Also when the configured path only LOOKS outside: a link that leads back into the repository.
        var link = Path.Combine(s.Dir, "link");
        Directory.CreateSymbolicLink(link, s.Top);
        using var viaLink = s.Repo.NewServices(o => o.WorktreesDirectory = Path.Combine(link, "trees"));
        Assert.Equal("git.worktree_directory_inside_repository",
            (await viaLink.GetRequiredService<IGitService>().AddWorktreeAsync("feat", null, null, default)).Error!.Code);
        Assert.False(Directory.Exists(Path.Combine(s.Top, "trees")));
        Assert.Equal(["main"], s.Branches());
    }

    [Fact]
    public async Task A_linked_worktrees_directory_is_used_at_its_real_location()
    {
        using var s = new Sandbox();
        var real = Path.Combine(s.Dir, "real-trees");
        Directory.CreateDirectory(real);
        Directory.CreateSymbolicLink(s.Worktrees, real);

        var r = await s.Git.AddWorktreeAsync("feat", null, null, default);
        Assert.True(r.IsSuccess, r.Error?.ToString());
        Assert.Equal(Path.Combine(real, "feat"), r.Value.Path);
        Assert.Equal("feat", (await s.Git.ListWorktreesAsync(default)).Value.Worktrees[1].ManagedName);
        Assert.True((await s.Git.RemoveWorktreeAsync("feat", false, default)).IsSuccess);
    }

    [Fact]
    public void Setting_is_absolute_or_home_relative_and_read_once()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Null(WorktreeDirectorySetting.Expand(null));
        Assert.Null(WorktreeDirectorySetting.Expand("  "));
        Assert.Null(WorktreeDirectorySetting.Expand("relative/dir"));
        Assert.Equal(Path.GetFullPath("/x/y"), WorktreeDirectorySetting.Expand(" /x/y/ "));
        Assert.Equal(Path.Combine(home, "trees"), WorktreeDirectorySetting.Expand("~/trees"));
        Assert.Equal(Path.TrimEndingDirectorySeparator(home), WorktreeDirectorySetting.Expand("~"));

        var reads = 0;
        var setting = new WorktreeDirectorySetting(() => { reads++; return "/x"; });
        Assert.Equal(0, reads);
        Assert.Equal(setting.Value, setting.Value);
        Assert.Equal(1, reads);
    }
}
