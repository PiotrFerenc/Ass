using Ass.Application.Features.Coverage;

namespace Ass.Infrastructure.Git.Tests;

/// <summary>
/// The diff the coverage tools read: from a commit or a checkpoint to the working tree as it is, untracked files included, without
/// touching the user's index. The output is fed to the application's own parser, so both ends are pinned together.
/// </summary>
public class WorkingTreeDiffTests
{
    private static TestRepo Repo()
    {
        var r = new TestRepo();
        r.InitWithUser();
        r.Write("src/A.cs", "class A\n{\n    int One() => 1;\n}\n");
        r.Write("src/Old.cs", "class Old\n{\n    // a file that will be renamed\n    int Value() => 42;\n    int Other() => 43;\n}\n");
        r.Write("src/Gone.cs", "class Gone { }\n");
        r.Write("README.md", "readme\n");
        r.Run("add", "-A");
        r.Run("commit", "-q", "-m", "base");
        return r;
    }

    private static Dictionary<string, int[]> Lines(string diff) => ChangedLines.Parse(diff).ToDictionary(f => f.Path, f => f.Lines.ToArray());

    [Fact]
    public async Task Against_head_staged_unstaged_and_untracked_changes_are_all_there()
    {
        using var r = Repo();
        r.Write("src/A.cs", "class A\n{\n    int One() => 1;\n    int Two() => 2;\n}\n");   // unstaged
        r.Write("src/Staged.cs", "class Staged { }\n");
        r.Run("add", "src/Staged.cs");                                                       // staged
        r.Write("src/New.cs", "class New\n{\n}\n");                                          // untracked
        r.Run("mv", "src/Old.cs", "src/Renamed.cs");
        r.Write("src/Renamed.cs", "class Old\n{\n    // a file that will be renamed\n    int Value() => 42;\n    int Other() => 44;\n}\n");
        File.Delete(r.Path_("src/Gone.cs"));
        r.Write("README.md", "changed\n");
        var statusBefore = r.Run("status", "--porcelain");

        var diff = await r.Checkpoints.DiffWorkingTreeAsync("HEAD", "*.cs", default);

        Assert.True(diff.IsSuccess, diff.Error?.ToString());
        var lines = Lines(diff.Value);
        Assert.Equal(["src/A.cs", "src/New.cs", "src/Renamed.cs", "src/Staged.cs"], lines.Keys.Order(StringComparer.Ordinal));
        Assert.Equal([4], lines["src/A.cs"]);
        Assert.Equal([1, 2, 3], lines["src/New.cs"]);
        Assert.Equal([5], lines["src/Renamed.cs"]);   // followed as a rename: only the edited line, not the whole file
        Assert.Equal([1], lines["src/Staged.cs"]);
        Assert.True(ChangedLines.Parse(diff.Value).Single(f => f.Path == "src/New.cs").IsNew);
        Assert.DoesNotContain("README", diff.Value);
        Assert.Equal(statusBefore, r.Run("status", "--porcelain"));   // the user's index and working tree are as they were

        var everything = await r.Checkpoints.DiffWorkingTreeAsync("HEAD", null, default);
        Assert.Contains("README.md", Lines(everything.Value).Keys);
    }

    [Fact]
    public async Task Against_a_branch_or_commit_committed_changes_count_too()
    {
        using var r = Repo();
        r.Run("branch", "start");
        var start = r.Run("rev-parse", "HEAD").Trim();
        r.Write("src/A.cs", "class A\n{\n    int One() => 11;\n}\n");
        r.Run("commit", "-q", "-am", "second");
        r.Write("src/A.cs", "class A\n{\n    int One() => 11;\n    int Two() => 2;\n}\n");

        var sinceBranch = Lines((await r.Checkpoints.DiffWorkingTreeAsync("start", "*.cs", default)).Value);
        var sinceCommit = Lines((await r.Checkpoints.DiffWorkingTreeAsync(start, "*.cs", default)).Value);
        var sinceHead = Lines((await r.Checkpoints.DiffWorkingTreeAsync("HEAD", "*.cs", default)).Value);
        Assert.Equal([3, 4], sinceBranch["src/A.cs"]);
        Assert.Equal([3, 4], sinceCommit["src/A.cs"]);
        Assert.Equal([4], sinceHead["src/A.cs"]);
    }

    [Fact]
    public async Task Since_a_checkpoint_only_what_happened_after_it_shows_even_in_untracked_files()
    {
        using var r = Repo();
        r.Write("src/Untracked.cs", "class U\n{\n}\n");               // exists before the turn, never added to git
        r.Write("src/A.cs", "class A\n{\n    int One() => 100;\n}\n");   // the user's own uncommitted edit, also before the turn
        var checkpoint = (await r.Checkpoints.CreateAsync("before turn", default)).Value;

        r.Write("src/Untracked.cs", "class U\n{\n    int Added() => 1;\n}\n");
        r.Write("src/A.cs", "class A\n{\n    int One() => 100;\n    int Two() => 2;\n}\n");
        r.Write("src/Brand.cs", "class Brand { }\n");

        var diff = await r.Checkpoints.DiffSinceCheckpointAsync(checkpoint.Id, "*.cs", default);

        Assert.True(diff.IsSuccess, diff.Error?.ToString());
        var lines = Lines(diff.Value);
        Assert.Equal(["src/A.cs", "src/Brand.cs", "src/Untracked.cs"], lines.Keys.Order(StringComparer.Ordinal));
        Assert.Equal([4], lines["src/A.cs"]);            // not line 3: that edit predates the checkpoint
        Assert.Equal([3], lines["src/Untracked.cs"]);    // not the whole file
        Assert.Equal([1], lines["src/Brand.cs"]);

        Assert.Empty((await r.Checkpoints.DiffSinceCheckpointAsync((await r.Checkpoints.CreateAsync("now", default)).Value.Id, "*.cs", default)).Value);
    }

    [Fact]
    public async Task Coverage_measurements_and_other_agent_state_never_show_up()
    {
        using var r = Repo();
        r.Write(".ass/coverage/coverage.json", "{}");
        r.Write(".ass/coverage/run-abc/x/coverage.cobertura.xml", "<coverage/>");
        r.Write(".ass/coverage/Fake.cs", "class Fake { }\n");
        r.Write("sub/.ass/coverage/Fake.cs", "class Fake { }\n");

        var diff = await r.Checkpoints.DiffWorkingTreeAsync("HEAD", null, default);
        Assert.DoesNotContain(".ass/coverage", diff.Value);
        Assert.Contains("**/.ass/coverage/", File.ReadAllText(r.Path_(".git/info/exclude")));

        var checkpoint = (await r.Checkpoints.CreateAsync("cp", default)).Value;
        Assert.DoesNotContain(".ass/coverage", r.Run("ls-tree", "-r", "--name-only", "refs/ass/checkpoints/" + checkpoint.Id));
    }

    [Fact]
    public async Task In_a_subdirectory_workspace_paths_are_relative_to_the_workspace()
    {
        using var r = Repo();
        r.Write("other/B.cs", "class B { }\n");
        r.Run("add", "-A");
        r.Run("commit", "-q", "-m", "more");
        r.Write("src/A.cs", "class A\n{\n    int One() => 1;\n    int Two() => 2;\n}\n");
        r.Write("other/B.cs", "class B { int X; }\n");

        using var services = r.NewServices(o => o.WorkingDirectory = r.Path_("src"));
        var checkpoints = (Ass.Application.Abstractions.ICheckpointService)services.GetService(typeof(Ass.Application.Abstractions.ICheckpointService))!;
        var lines = Lines((await checkpoints.DiffWorkingTreeAsync("HEAD", "*.cs", default)).Value);

        Assert.Equal(["A.cs"], lines.Keys);   // as the workspace names it; files outside the workspace are not its business
    }

    [Theory]
    [InlineData("--output=/tmp/x", "validation.invalid")]
    [InlineData("-p", "validation.invalid")]
    [InlineData("a..b", "validation.invalid")]
    [InlineData("no-such-branch", "git.base_not_found")]
    [InlineData("", "validation.invalid")]
    public async Task A_bad_base_is_refused_before_or_by_git_and_never_read_as_an_option(string baseRef, string code)
    {
        using var r = Repo();
        var diff = await r.Checkpoints.DiffWorkingTreeAsync(baseRef, "*.cs", default);
        Assert.Equal(code, diff.Error!.Code);
        Assert.False(File.Exists("/tmp/x"));
    }

    [Fact]
    public async Task Bad_checkpoint_ids_and_path_patterns_are_refused()
    {
        using var r = Repo();
        Assert.Equal("checkpoint.invalid_id", (await r.Checkpoints.DiffSinceCheckpointAsync("../x", null, default)).Error!.Code);
        Assert.Equal("checkpoint.not_found", (await r.Checkpoints.DiffSinceCheckpointAsync("20260101T000000000-aaaaaa", null, default)).Error!.Code);
        Assert.Equal("git.invalid_pathspec", (await r.Checkpoints.DiffWorkingTreeAsync("HEAD", "--output=x", default)).Error!.Code);
        Assert.Equal("git.invalid_pathspec", (await r.Checkpoints.DiffWorkingTreeAsync("HEAD", ":(exclude)*.cs", default)).Error!.Code);
    }

    [Fact]
    public async Task Without_a_repository_or_a_commit_the_answer_is_an_error_not_an_exception()
    {
        using var none = new TestRepo();
        Assert.True((await none.Checkpoints.DiffWorkingTreeAsync("HEAD", "*.cs", default)).IsFailure);

        using var empty = new TestRepo();
        empty.InitWithUser();
        empty.Write("A.cs", "class A { }\n");
        Assert.Equal("git.base_not_found", (await empty.Checkpoints.DiffWorkingTreeAsync("HEAD", "*.cs", default)).Error!.Code);
    }
}
