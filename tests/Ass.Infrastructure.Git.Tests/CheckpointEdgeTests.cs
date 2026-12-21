using Ass.Application.Abstractions;
using Ass.Infrastructure.Git;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Infrastructure.Git.Tests;

/// <summary>What /undo relies on: failure paths, odd working trees and the files a restore must never touch.</summary>
public class CheckpointEdgeTests
{
    private static bool Root => Environment.UserName == "root";
    private const UnixFileMode Rwx = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static async Task<TestRepo> NewRepoAsync()
    {
        var r = new TestRepo();
        r.Write("a.txt", "a1");
        r.Write("dir/file.txt", "f1");
        await r.Git.InitAsync(default);
        return r;
    }

    private static string[] TempIndexes(TestRepo r) => [.. Directory.GetFiles(r.Path_(".git"), "ass-index-*").Select(Path.GetFileName).Cast<string>()];

    [Fact]
    public async Task Outside_a_repository_every_operation_fails_with_its_own_code_and_creates_nothing()
    {
        using var r = new TestRepo();
        r.Write("a.txt", "a");
        Assert.Equal("checkpoint.not_repository", (await r.Checkpoints.CreateAsync("x", default)).Error?.Code);
        Assert.Equal("checkpoint.list_failed", (await r.Checkpoints.ListAsync(default)).Error?.Code);
        Assert.Equal("checkpoint.not_found", (await r.Checkpoints.RestoreAsync("20260101T000000000-abcdef", default)).Error?.Code);
        Assert.Equal(["a.txt"], Directory.GetFileSystemEntries(r.Root).Select(Path.GetFileName));
        Assert.Equal("a", r.Read("a.txt"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("-x")]
    [InlineData(".hidden")]
    [InlineData("a b")]
    [InlineData("a/b")]
    [InlineData("../x")]
    [InlineData("x^{tree}")]
    [InlineData("x;rm")]
    [InlineData("HEAD~1")]
    public async Task Restore_rejects_ids_that_are_not_plain_names_before_running_git(string id)
    {
        using var r = await NewRepoAsync();
        r.Write("a.txt", "changed");
        var res = await r.Checkpoints.RestoreAsync(id, default);
        Assert.Equal("checkpoint.invalid_id", res.Error?.Code);
        Assert.Equal("changed", r.Read("a.txt"));
    }

    [Fact]
    public async Task Restore_never_follows_a_ref_outside_the_checkpoint_namespace()
    {
        using var r = await NewRepoAsync();
        r.Run("branch", "feature");
        r.Run("tag", "v1");
        r.Write("a.txt", "changed");
        foreach (var name in new[] { "feature", "v1", "HEAD", "master", "main" })
            Assert.Equal("checkpoint.not_found", (await r.Checkpoints.RestoreAsync(name, default)).Error?.Code);
        Assert.Equal("changed", r.Read("a.txt"));
    }

    [Fact]
    public async Task Labels_are_reduced_to_one_trimmed_line_of_at_most_200_characters()
    {
        using var r = await NewRepoAsync();
        var first = (await r.Checkpoints.CreateAsync("  first line \nsecond line\nthird", default)).Value;
        Assert.Equal("first line", first.Label);
        r.Write("a.txt", "a2");
        var blank = (await r.Checkpoints.CreateAsync(" \n ignored", default)).Value;
        Assert.Equal("checkpoint", blank.Label);
        r.Write("a.txt", "a3");
        var longOne = (await r.Checkpoints.CreateAsync(new string('x', 500), default)).Value;
        Assert.Equal(new string('x', 200), longOne.Label);
        r.Write("a.txt", "a4");
        var nullLabel = (await r.Checkpoints.CreateAsync(null!, default)).Value;
        Assert.Equal("checkpoint", nullLabel.Label);

        // what is listed is what was stored
        var listed = (await r.Checkpoints.ListAsync(default)).Value.ToDictionary(c => c.Id, c => c.Label);
        Assert.Equal("first line", listed[first.Id]);
        Assert.Equal("checkpoint", listed[blank.Id]);
        Assert.Equal(new string('x', 200), listed[longOne.Id]);
        Assert.Equal("first line", r.Run("log", "-1", "--format=%B", "refs/ass/checkpoints/" + first.Id).Trim());
    }

    [Fact]
    public async Task Restore_of_an_unchanged_tree_reports_nothing_and_touches_nothing()
    {
        using var r = await NewRepoAsync();
        var cp = (await r.Checkpoints.CreateAsync("c", default)).Value;
        var stamp = File.GetLastWriteTimeUtc(r.Path_("a.txt"));
        var res = (await r.Checkpoints.RestoreAsync(cp.Id, default)).Value;
        Assert.Equal((0, 0), (res.Written, res.Deleted));
        Assert.Empty(res.Errors);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(r.Path_("a.txt")));
        Assert.Empty(TempIndexes(r));
    }

    [Fact]
    public async Task Restore_reports_counts_of_written_and_deleted_files_and_prunes_emptied_directories_only()
    {
        using var r = await NewRepoAsync();
        r.Write(".gitignore", "*.log\n");
        r.Write("keep/tracked.txt", "t");
        var cp = (await r.Checkpoints.CreateAsync("c", default)).Value;

        r.Write("a.txt", "a2");                         // modified  -> written
        File.Delete(r.Path_("dir/file.txt"));           // deleted   -> written
        r.Write("new/deep/x.txt", "n");                 // added     -> deleted, directories pruned
        r.Write("new/deep/y.txt", "n");
        r.Write("keep/extra.txt", "n");                 // added next to a tracked file: directory stays
        r.Write("mixed/added.txt", "n");                // added next to an ignored file: directory stays with the ignored file
        r.Write("mixed/run.log", "ignored");

        var res = (await r.Checkpoints.RestoreAsync(cp.Id, default)).Value;
        Assert.Equal((2, 4), (res.Written, res.Deleted));
        Assert.Empty(res.Errors);
        Assert.Equal("a1", r.Read("a.txt"));
        Assert.Equal("f1", r.Read("dir/file.txt"));
        Assert.False(Directory.Exists(r.Path_("new")));
        Assert.Equal(["tracked.txt"], Directory.GetFiles(r.Path_("keep")).Select(Path.GetFileName));
        Assert.Equal(["run.log"], Directory.GetFiles(r.Path_("mixed")).Select(Path.GetFileName));
        Assert.Empty(TempIndexes(r));
    }

    [Fact]
    public async Task Restore_replaces_a_link_that_took_the_place_of_a_directory_without_touching_what_it_points_to()
    {
        if (OperatingSystem.IsWindows()) return;
        using var r = await NewRepoAsync();
        using var outside = new TestRepo();
        outside.Write("file.txt", "outside content");
        outside.Write("other.txt", "outside other");
        var cp = (await r.Checkpoints.CreateAsync("c", default)).Value;

        Directory.Delete(r.Path_("dir"), true);
        Directory.CreateSymbolicLink(r.Path_("dir"), outside.Root);

        var res = await r.Checkpoints.RestoreAsync(cp.Id, default);
        Assert.True(res.IsSuccess, res.Error?.ToString());
        Assert.Empty(res.Value.Errors);
        Assert.Null(new DirectoryInfo(r.Path_("dir")).LinkTarget);
        Assert.Equal("f1", r.Read("dir/file.txt"));
        Assert.Equal("outside content", outside.Read("file.txt"));
        Assert.Equal("outside other", outside.Read("other.txt"));
        Assert.Equal(["file.txt", "other.txt"], Directory.GetFiles(outside.Root).Select(Path.GetFileName).Order());
    }

    [Fact]
    public async Task Restore_turns_a_file_that_became_a_link_back_into_the_file_and_leaves_the_link_target_alone()
    {
        if (OperatingSystem.IsWindows()) return;
        using var r = await NewRepoAsync();
        r.Write("target.txt", "target content");
        var cp = (await r.Checkpoints.CreateAsync("c", default)).Value;

        File.Delete(r.Path_("a.txt"));
        File.CreateSymbolicLink(r.Path_("a.txt"), "target.txt");

        var res = (await r.Checkpoints.RestoreAsync(cp.Id, default)).Value;
        Assert.Empty(res.Errors);
        Assert.Equal((1, 1), (res.Written, res.Deleted));       // a type change is a delete followed by a write
        Assert.Null(new FileInfo(r.Path_("a.txt")).LinkTarget);
        Assert.Equal("a1", r.Read("a.txt"));
        Assert.Equal("target content", r.Read("target.txt"));
    }

    [Fact]
    public async Task Restore_brings_back_a_link_that_was_replaced_by_a_directory_or_removed()
    {
        if (OperatingSystem.IsWindows()) return;
        using var r = await NewRepoAsync();
        File.CreateSymbolicLink(r.Path_("link"), "a.txt");
        File.CreateSymbolicLink(r.Path_("dangling"), "nowhere");
        var cp = (await r.Checkpoints.CreateAsync("c", default)).Value;

        File.Delete(r.Path_("link"));
        r.Write("link/inner.txt", "now a directory");
        File.Delete(r.Path_("dangling"));

        var res = (await r.Checkpoints.RestoreAsync(cp.Id, default)).Value;
        Assert.Empty(res.Errors);
        Assert.Equal("a.txt", new FileInfo(r.Path_("link")).LinkTarget);
        Assert.Equal("nowhere", new FileInfo(r.Path_("dangling")).LinkTarget);
        Assert.Equal("a1", r.Read("a.txt"));
    }

    [Fact]
    public async Task Nested_repositories_are_left_exactly_as_they_are()
    {
        using var r = new TestRepo();
        r.Write("a.txt", "a1");
        Directory.CreateDirectory(r.Path_("vendor/lib"));
        r.Run("-C", "vendor/lib", "init", "-q");
        r.Run("-C", "vendor/lib", "config", "user.name", "Tester");
        r.Run("-C", "vendor/lib", "config", "user.email", "t@example.com");
        r.Run("-C", "vendor/lib", "config", "commit.gpgsign", "false");
        r.Write("vendor/lib/lib.txt", "v1");
        r.Run("-C", "vendor/lib", "add", "-A");
        r.Run("-C", "vendor/lib", "commit", "-q", "-m", "v1");
        await r.Git.InitAsync(default);
        var cp = (await r.Checkpoints.CreateAsync("c", default)).Value;

        // The nested repository moves on (new commit, uncommitted edit) while the outer tree changes too.
        r.Write("vendor/lib/lib.txt", "v2");
        r.Run("-C", "vendor/lib", "commit", "-q", "-am", "v2");
        var nestedHead = r.Run("-C", "vendor/lib", "rev-parse", "HEAD").Trim();
        r.Write("vendor/lib/lib.txt", "v3 uncommitted");
        r.Write("a.txt", "a2");

        var res = (await r.Checkpoints.RestoreAsync(cp.Id, default)).Value;
        Assert.Empty(res.Errors);
        Assert.Equal((1, 0), (res.Written, res.Deleted));
        Assert.Equal("a1", r.Read("a.txt"));
        Assert.Equal("v3 uncommitted", r.Read("vendor/lib/lib.txt"));
        Assert.Equal(nestedHead, r.Run("-C", "vendor/lib", "rev-parse", "HEAD").Trim());
        Assert.True(Directory.Exists(r.Path_("vendor/lib/.git")));
    }

    [Fact]
    public async Task Create_fails_cleanly_when_a_file_cannot_be_read_and_leaves_index_refs_and_temp_files_alone()
    {
        if (OperatingSystem.IsWindows() || Root) return;
        using var r = await NewRepoAsync();
        r.Write("staged.txt", "s");
        r.Run("add", "staged.txt");
        var indexBefore = r.Run("ls-files", "--stage");
        r.Write("unreadable.txt", "secret");
        File.SetUnixFileMode(r.Path_("unreadable.txt"), UnixFileMode.None);
        try
        {
            var res = await r.Checkpoints.CreateAsync("c", default);
            Assert.Equal("checkpoint.add_failed", res.Error?.Code);
            Assert.Contains("unreadable.txt", res.Error!.Message);
            Assert.Empty((await r.Checkpoints.ListAsync(default)).Value);
            Assert.Equal(indexBefore, r.Run("ls-files", "--stage"));
            Assert.Empty(TempIndexes(r));
        }
        finally { File.SetUnixFileMode(r.Path_("unreadable.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite); }

        // once the file is readable again the same service creates checkpoints as usual
        Assert.True((await r.Checkpoints.CreateAsync("c", default)).IsSuccess);
    }

    [Fact]
    public async Task Restore_that_cannot_write_one_file_still_writes_the_others_and_names_the_failure()
    {
        if (OperatingSystem.IsWindows() || Root) return;
        using var r = await NewRepoAsync();
        r.Write("ro/locked.txt", "l1");
        r.Write("b.txt", "b1");
        var cp = (await r.Checkpoints.CreateAsync("c", default)).Value;
        r.Write("a.txt", "a2");
        r.Write("b.txt", "b2");
        r.Write("ro/locked.txt", "l2");
        File.SetUnixFileMode(r.Path_("ro"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var res = await r.Checkpoints.RestoreAsync(cp.Id, default);
            Assert.True(res.IsSuccess, res.Error?.ToString());
            var error = Assert.Single(res.Value.Errors);
            Assert.StartsWith("write ro/locked.txt: ", error);
            Assert.Equal((2, 0), (res.Value.Written, res.Value.Deleted));
            Assert.Equal("a1", r.Read("a.txt"));
            Assert.Equal("b1", r.Read("b.txt"));
            Assert.Equal("l2", r.Read("ro/locked.txt"));
            Assert.Empty(TempIndexes(r));
        }
        finally { File.SetUnixFileMode(r.Path_("ro"), Rwx); }

        // the failed file is restored by simply trying again
        var again = (await r.Checkpoints.RestoreAsync(cp.Id, default)).Value;
        Assert.Empty(again.Errors);
        Assert.Equal((1, 0), (again.Written, again.Deleted));
        Assert.Equal("l1", r.Read("ro/locked.txt"));
    }

    [Fact]
    public async Task A_foreign_ref_among_the_checkpoints_does_not_stop_new_ones_from_being_stored()
    {
        using var r = await NewRepoAsync();
        var tree = r.Run("rev-parse", "HEAD^{tree}").Trim();
        // Sorts after every real id, so it is the "newest" one the service looks at; it is a tree, not a commit.
        r.Run("update-ref", "refs/ass/checkpoints/zzz-not-a-commit", tree);
        r.Run("update-ref", "refs/ass/checkpoints/zz/nested", "HEAD");

        var first = (await r.Checkpoints.CreateAsync("one", default)).Value;
        Assert.NotEqual("zzz-not-a-commit", first.Id);
        Assert.Matches("^[0-9]{8}T[0-9]{9}-[0-9a-f]{6}$", first.Id);
        Assert.Equal("commit", r.Run("cat-file", "-t", "refs/ass/checkpoints/" + first.Id).Trim());

        r.Write("a.txt", "a2");
        Assert.True((await r.Checkpoints.RestoreAsync(first.Id, default)).IsSuccess);
        Assert.Equal("a1", r.Read("a.txt"));
        Assert.Contains((await r.Checkpoints.ListAsync(default)).Value, c => c.Id == first.Id && c.Label == "one");
    }

    [Fact]
    public async Task A_checkpoint_of_an_empty_repository_restores_to_empty()
    {
        using var r = new TestRepo();
        r.InitWithUser();
        var cp = (await r.Checkpoints.CreateAsync("empty", default)).Value;
        r.Write("a.txt", "a");
        r.Write("d/b.txt", "b");

        var res = (await r.Checkpoints.RestoreAsync(cp.Id, default)).Value;
        Assert.Equal((0, 2), (res.Written, res.Deleted));
        Assert.Equal([".git"], Directory.GetFileSystemEntries(r.Root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Cancelled_calls_throw_and_leave_the_gate_free_for_the_next_one()
    {
        using var r = await NewRepoAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.Checkpoints.CreateAsync("c", cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.Checkpoints.ListAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => r.Checkpoints.RestoreAsync("20260101T000000000-abcdef", cts.Token));
        Assert.True((await r.Checkpoints.CreateAsync("c", default)).IsSuccess);
    }
}
