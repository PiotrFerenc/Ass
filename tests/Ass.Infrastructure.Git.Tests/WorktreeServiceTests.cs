using System.Text;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Infrastructure.Git.Tests;

public class WorktreeServiceTests
{
    private static IWorktreeService Service(TestRepo r) => r.Services.GetRequiredService<IWorktreeService>();

    private static async Task<TestRepo> NewRepoAsync()
    {
        var r = new TestRepo();
        r.Write(".gitignore", "*.log\n");
        r.Write("a.txt", string.Concat(Enumerable.Range(1, 30).Select(i => $"line {i}\n")));
        r.Write("src/gone.txt", "bye\n");
        await r.Git.InitAsync(default);
        return r;
    }

    private static async Task<Worktree> CreateAsync(TestRepo r)
    {
        var w = await Service(r).CreateAsync(default);
        Assert.True(w.IsSuccess, w.Error?.ToString());
        return w.Value;
    }

    /// <summary>One sub-agent from start to end: a copy, an edit in it, the change collected, the copy removed.</summary>
    private static async Task<WorktreeChange> ChangeAsync(TestRepo r, Action<string> edit)
    {
        var w = await CreateAsync(r);
        edit(w.RootPath);
        var c = await Service(r).CollectAsync(w, default);
        await Service(r).RemoveAsync(w);
        Assert.True(c.IsSuccess, c.Error?.ToString());
        return c.Value;
    }

    private static void Replace(string root, string file, string from, string to) =>
        File.WriteAllText(Path.Combine(root, file), File.ReadAllText(Path.Combine(root, file)).Replace(from, to));

    [Fact]
    public async Task The_copy_has_the_uncommitted_state_and_the_workspace_stays_untouched_until_the_change_is_applied()
    {
        using var r = await NewRepoAsync();
        r.Write("a.txt", r.Read("a.txt") + "uncommitted\n");
        r.Write("new.txt", "untracked\n");
        r.Write("x.log", "ignored");
        r.Run("add", "new.txt");
        var index = r.Run("ls-files", "-s");
        var head = r.Run("rev-parse", "HEAD");

        var change = await ChangeAsync(r, root =>
        {
            Assert.EndsWith("uncommitted\n", File.ReadAllText(Path.Combine(root, "a.txt")));
            Assert.True(File.Exists(Path.Combine(root, "new.txt")));
            Assert.False(File.Exists(Path.Combine(root, "x.log")));
            Replace(root, "a.txt", "line 3\n", "LINE 3\n");
            File.Delete(Path.Combine(root, "src/gone.txt"));
            Directory.CreateDirectory(Path.Combine(root, "lib"));
            File.WriteAllText(Path.Combine(root, "lib/b.txt"), "b\n");
        });

        Assert.Equal([new("a.txt", 'M', 1, 1), new("lib/b.txt", 'A', 1, 0), new WorktreeFile("src/gone.txt", 'D', 0, 1)], change.Files);
        Assert.Contains("line 3\n", r.Read("a.txt"));
        Assert.False(r.Exists("lib/b.txt"));

        var preview = await Service(r).PreviewAsync([change.Id], default);
        Assert.Contains("-line 3\n+LINE 3\n", preview.Value);
        Assert.False(r.Exists("lib/b.txt"));

        var applied = await Service(r).ApplyAsync([change.Id], default);
        Assert.Equal(["a.txt", "lib/b.txt", "src/gone.txt"], applied.Value.ChangedFiles);
        Assert.Contains("LINE 3\n", r.Read("a.txt"));
        Assert.EndsWith("uncommitted\n", r.Read("a.txt"));
        Assert.Equal("b\n", r.Read("lib/b.txt"));
        Assert.False(r.Exists("src/gone.txt"));
        Assert.Equal("ignored", r.Read("x.log"));
        Assert.Equal((index, head), (r.Run("ls-files", "-s"), r.Run("rev-parse", "HEAD")));   // the user's index and branch
        Assert.Equal("worktree.unknown_change", (await Service(r).ApplyAsync([change.Id], default)).Error!.Code);
    }

    [Fact]
    public async Task Changes_to_different_places_merge_also_with_what_the_user_changed_meanwhile()
    {
        using var r = await NewRepoAsync();
        var one = await ChangeAsync(r, root => Replace(root, "a.txt", "line 3\n", "ONE\n"));
        var two = await ChangeAsync(r, root => Replace(root, "a.txt", "line 28\n", "TWO\n"));
        r.Write("a.txt", r.Read("a.txt").Replace("line 15\n", "USER\n"));

        var applied = await Service(r).ApplyAsync([one.Id, two.Id], default);

        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        var text = r.Read("a.txt");
        Assert.All(new[] { "ONE\n", "TWO\n", "USER\n" }, s => Assert.Contains(s, text));
    }

    [Fact]
    public async Task A_conflict_names_the_file_and_writes_nothing_and_the_changes_can_still_be_applied_alone()
    {
        using var r = await NewRepoAsync();
        var one = await ChangeAsync(r, root => { Replace(root, "a.txt", "line 3\n", "ONE\n"); File.WriteAllText(Path.Combine(root, "one.txt"), "1"); });
        var two = await ChangeAsync(r, root => Replace(root, "a.txt", "line 3\n", "TWO\n"));
        var before = r.Read("a.txt");

        foreach (var error in new[] { (await Service(r).PreviewAsync([one.Id, two.Id], default)).Error!, (await Service(r).ApplyAsync([one.Id, two.Id], default)).Error! })
        {
            Assert.Equal("worktree.conflict", error.Code);
            Assert.Contains($"'{two.Id}'", error.Message);
            Assert.Contains("conflicts in a.txt", error.Message);
        }
        Assert.Equal(before, r.Read("a.txt"));
        Assert.False(r.Exists("one.txt"));

        Assert.True((await Service(r).ApplyAsync([one.Id], default)).IsSuccess);
        Assert.Contains("ONE\n", r.Read("a.txt"));
        Assert.Equal("worktree.conflict", (await Service(r).ApplyAsync([two.Id], default)).Error!.Code);
    }

    [Fact]
    public async Task A_file_deleted_in_the_workspace_and_edited_in_the_copy_is_a_conflict()
    {
        using var r = await NewRepoAsync();
        var c = await ChangeAsync(r, root => Replace(root, "a.txt", "line 3\n", "ONE\n"));
        File.Delete(r.Path_("a.txt"));
        var e = (await Service(r).ApplyAsync([c.Id], default)).Error!;
        Assert.Equal("worktree.conflict", e.Code);
        Assert.Contains("a.txt", e.Message);
        Assert.False(r.Exists("a.txt"));
    }

    [Fact]
    public async Task Bytes_survive_binary_files_other_encodings_and_line_endings()
    {
        using var r = await NewRepoAsync();
        r.WriteBytes("latin.txt", Encoding.Latin1.GetBytes("zażółć é\r\nzwei ü\r\n"));
        r.WriteBytes("pic.bin", [0, 1, 2, 255]);
        var latin = Encoding.Latin1.GetBytes("é changed \r\nzwei ü\r\n");
        var c = await ChangeAsync(r, root =>
        {
            File.WriteAllBytes(Path.Combine(root, "latin.txt"), latin);
            File.WriteAllBytes(Path.Combine(root, "pic.bin"), [9, 0, 255, 254]);
            File.WriteAllText(Path.Combine(root, "zażółć gęślą.txt"), "ok");
        });
        Assert.True((await Service(r).ApplyAsync([c.Id], default)).IsSuccess);
        Assert.Equal(latin, File.ReadAllBytes(r.Path_("latin.txt")));
        Assert.Equal([9, 0, 255, 254], File.ReadAllBytes(r.Path_("pic.bin")));
        Assert.Equal("ok", r.Read("zażółć gęślą.txt"));
    }

    [Fact]
    public async Task Build_output_is_never_part_of_a_change_and_no_change_is_kept_when_nothing_else_changed()
    {
        using var r = await NewRepoAsync();   // its .gitignore knows neither bin/ nor obj/
        var c = await ChangeAsync(r, root =>
        {
            Directory.CreateDirectory(Path.Combine(root, "src/bin/Debug"));
            File.WriteAllText(Path.Combine(root, "src/bin/Debug/x.dll"), "x");
            Directory.CreateDirectory(Path.Combine(root, "obj"));
            File.WriteAllText(Path.Combine(root, "obj/y.json"), "y");
        });
        Assert.Empty(c.Files);
        Assert.Equal("worktree.unknown_change", (await Service(r).ApplyAsync([c.Id], default)).Error!.Code);
    }

    [Fact]
    public async Task Removing_leaves_no_trace_and_checkpoints_are_not_affected()
    {
        using var r = await NewRepoAsync();
        var checkpoint = (await r.Checkpoints.CreateAsync("before", default)).Value;
        var w = await CreateAsync(r);
        Assert.StartsWith(r.Path_(WorktreeService.Directory_), w.Path);
        Assert.Equal("", r.Run("status", "--porcelain"));   // the copy is ignored
        Assert.Equal(checkpoint.Id, (await r.Checkpoints.CreateAsync("again", default)).Value.Id);
        await Service(r).RemoveAsync(w);
        Assert.False(Directory.Exists(w.Path));
        Assert.Single(r.Run("worktree", "list").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Single((await r.Checkpoints.ListAsync(default)).Value);
    }

    [Fact]
    public async Task A_workspace_below_the_repository_root_works_on_its_own_directory()
    {
        using var outer = await NewRepoAsync();
        outer.Write("app/x.txt", "1\n2\n3\n");
        using var r = new TestRepo(root: outer.Path_("app"));
        var c = await ChangeAsync(r, root =>
        {
            Assert.EndsWith("/app", root.Replace('\\', '/'));
            Replace(root, "x.txt", "2\n", "two\n");
        });
        Assert.Equal([new WorktreeFile("x.txt", 'M', 1, 1)], c.Files);
        Assert.Contains("+two", (await Service(r).PreviewAsync([c.Id], default)).Value);
        Assert.Equal(["x.txt"], (await Service(r).ApplyAsync([c.Id], default)).Value.ChangedFiles);
        Assert.Equal("1\ntwo\n3\n", outer.Read("app/x.txt"));
    }

    [Fact]
    public async Task Outside_a_repository_creating_fails_and_a_cleared_change_is_unknown()
    {
        using var none = new TestRepo();
        Assert.True((await Service(none).CreateAsync(default)).IsFailure);

        using var r = await NewRepoAsync();
        var c = await ChangeAsync(r, root => File.WriteAllText(Path.Combine(root, "n.txt"), "n"));
        Service(r).Clear();
        Assert.Equal("worktree.unknown_change", (await Service(r).PreviewAsync([c.Id], default)).Error!.Code);
    }
}
