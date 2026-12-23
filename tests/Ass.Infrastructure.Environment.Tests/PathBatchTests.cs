using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

public class PathBatchTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static PathOperation Copy(string from, string to, bool overwrite = false) => new(PathOperationKind.Copy, from, to, overwrite);
    private static PathOperation Move(string from, string to, bool overwrite = false) => new(PathOperationKind.Move, from, to, overwrite);
    private static PathOperation Delete(string path, bool recursive = false) => new(PathOperationKind.Delete, path, Recursive: recursive);

    private static string[] Tree(TestDir d) =>
        Directory.EnumerateFileSystemEntries(d.Path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Order().ToArray();

    /// <summary>Preview and apply refuse with the same error, and nothing changes. Returns the message.</summary>
    private static async Task<string> Refused(TestDir d, params PathOperation[] operations)
    {
        var sut = new PathOperationsService(d.Workspace());
        var before = Tree(d);
        var preview = await sut.PreviewBatchAsync(operations, Ct);
        var apply = await sut.ApplyBatchAsync(operations, Ct);
        Assert.Equal("path.batch_refused", apply.Error?.Code);
        Assert.Equal(preview.Error, apply.Error);
        Assert.Equal(before, Tree(d));
        return apply.Error!.Message;
    }

    [Fact]
    public async Task Deletes_files_and_directories_in_one_go()
    {
        using var d = new TestDir();
        d.Write(".gitignore", "*.env\n");
        d.Write("a.txt", "A");
        d.Write("b.env", "B");
        d.Write("dir/c.env", "C");
        d.Write("dir/d.txt", "D");
        d.Write("keep.txt", "K");
        var sut = new PathOperationsService(d.Workspace());
        PathOperation[] all = [Delete("a.txt", true), Delete("b.env", true), Delete("dir", true)];

        var before = Tree(d);
        var preview = (await sut.PreviewBatchAsync(all, Ct)).Value;
        Assert.Equal(2, preview.NotInCheckpoint);
        Assert.Equal([1, 1, 2], preview.Changes.Select(c => c.Files));
        Assert.Equal(before, Tree(d));

        Assert.True((await sut.ApplyBatchAsync(all, Ct)).IsSuccess);
        Assert.Equal([d.InRoot(".gitignore"), d.InRoot("keep.txt")], Directory.GetFileSystemEntries(d.InRoot("")).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Moves_several_files_and_copies_one_file_to_several_places()
    {
        using var d = new TestDir();
        d.Write("a.txt", "A");
        d.Write("b.txt", "B");
        d.Write("old.txt", "old");
        var sut = new PathOperationsService(d.Workspace());
        Assert.True((await sut.ApplyBatchAsync([Move("a.txt", "x/a.txt"), Move("b.txt", "old.txt", overwrite: true)], Ct)).IsSuccess);
        Assert.Equal("B", File.ReadAllText(d.InRoot("old.txt")));
        Assert.True((await sut.ApplyBatchAsync([Copy("x/a.txt", "y/1.txt"), Copy("x/a.txt", "y/2.txt")], Ct)).IsSuccess);
        Assert.Equal("AA", File.ReadAllText(d.InRoot("y/1.txt")) + File.ReadAllText(d.InRoot("y/2.txt")));
        Assert.False(File.Exists(d.InRoot("a.txt")) || File.Exists(d.InRoot("b.txt")));
    }

    [Fact]
    public async Task One_refused_entry_refuses_all_and_every_problem_is_named()
    {
        using var d = new TestDir();
        d.Write("a.txt", "A");
        d.Write("dir/b.txt", "B");
        var message = await Refused(d, Delete("a.txt"), Delete("nope"), Delete("dir"), Delete("../x"), Delete(".git"));
        Assert.StartsWith("Nothing was changed; 4 problem(s) in 5 entries:", message);
        foreach (var code in new[] { "file.not_found", "file.directory_not_empty", "path.outside_root", "path.protected" }) Assert.Contains($"[{code}]", message);
    }

    [Fact]
    public async Task Entries_that_depend_on_each_other_are_refused()
    {
        using var d = new TestDir();
        d.Write("a.txt", "A");
        d.Write("b.txt", "B");
        d.Write("dir/c.txt", "C");
        Assert.Contains("[path.overlap]", await Refused(d, Delete("a.txt"), Delete("./a.txt")));
        Assert.Contains("'dir' and 'dir/c.txt'", await Refused(d, Delete("dir", true), Delete("dir/c.txt", true)));
        Assert.Contains("[path.overlap]", await Refused(d, Move("a.txt", "n.txt"), Move("b.txt", "n.txt")));
        Assert.Contains("[path.overlap]", await Refused(d, Move("a.txt", "b.txt", overwrite: true), Move("b.txt", "n.txt")));
        Assert.Contains("[path.overlap]", await Refused(d, Copy("a.txt", "dir/a.txt"), Copy("dir", "dir2")));
        Assert.Contains("[path.overlap]", await Refused(d, Copy("a.txt", "n"), Copy("b.txt", "n/b.txt")));
    }

    [Fact]
    public async Task A_failure_half_way_stops_the_batch_and_says_what_was_done()
    {
        using var d = new TestDir();
        foreach (var name in new[] { "a", "b", "c", "file" }) d.Write(name, name);
        // The parent of the second destination is a file: only the file system finds out.
        var r = await new PathOperationsService(d.Workspace()).ApplyBatchAsync([Move("a", "x/a"), Move("b", "file/b"), Move("c", "x/c")], Ct);
        Assert.Equal("file.move_failed", r.Error?.Code);
        Assert.StartsWith("Stopped at 'b' (entry 2 of 3): ", r.Error!.Message);
        Assert.EndsWith("The 1 entries before it are done, the 1 after it were not touched.", r.Error.Message);
        Assert.True(File.Exists(d.InRoot("x/a")) && File.Exists(d.InRoot("b")) && File.Exists(d.InRoot("c")));
    }
}
