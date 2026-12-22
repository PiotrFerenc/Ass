using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Environment.Tests;

public class PathOperationsTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static PathOperation Copy(string from, string to, bool overwrite = false) => new(PathOperationKind.Copy, from, to, overwrite);
    private static PathOperation Move(string from, string to, bool overwrite = false) => new(PathOperationKind.Move, from, to, overwrite);
    private static PathOperation Delete(string path, bool recursive = false) => new(PathOperationKind.Delete, path, Recursive: recursive);

    private static Task<Result<PathChange>> Apply(TestDir d, PathOperation o) => new PathOperationsService(d.Workspace()).ApplyAsync(o, Ct);

    /// <summary>Preview and apply must refuse with the same code, and nothing may change.</summary>
    private static async Task Refused(TestDir d, PathOperation o, string code, bool previewSucceeds = false)
    {
        string[] Tree() => Directory.EnumerateFileSystemEntries(d.Path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Order().ToArray();
        var before = Tree();
        Assert.Equal(previewSucceeds ? null : code, (await new PathOperationsService(d.Workspace()).PreviewAsync(o, Ct)).Error?.Code);
        Assert.Equal(code, (await Apply(d, o)).Error?.Code);
        Assert.Equal(before, Tree());
    }

    [Fact]
    public async Task Copies_a_binary_file_and_creates_missing_parents()
    {
        using var d = new TestDir();
        File.WriteAllBytes(d.InRoot("a.bin"), [1, 0, 2]);
        var r = await Apply(d, Copy("a.bin", "x/y/b.bin"));
        Assert.True(r.IsSuccess, r.Error?.Message);
        Assert.Equal(("a.bin", "x/y/b.bin", 1, 3L), (r.Value.Source, r.Value.Destination, r.Value.Files, r.Value.Bytes));
        Assert.Equal([1, 0, 2], File.ReadAllBytes(d.InRoot("x/y/b.bin")));
        Assert.True(File.Exists(d.InRoot("a.bin")));
        Assert.Single(Directory.GetFileSystemEntries(d.InRoot("x/y")));   // no temporary file left
    }

    [Fact]
    public async Task Copies_a_directory_with_empty_directories()
    {
        using var d = new TestDir();
        d.Write("src/a.txt", "A");
        d.Write("src/sub/b.txt", "B");
        Directory.CreateDirectory(d.InRoot("src/empty"));
        var r = await Apply(d, Copy("src", "dst"));
        Assert.Equal(2, r.Value.Files);
        Assert.Equal(["src/a.txt", "src/sub/b.txt"], r.Value.Sample);
        Assert.Equal("B", File.ReadAllText(d.InRoot("dst/sub/b.txt")));
        Assert.True(Directory.Exists(d.InRoot("dst/empty")));
        Assert.True(File.Exists(d.InRoot("src/a.txt")));
    }

    [Fact]
    public async Task Moves_and_renames_files_and_directories()
    {
        using var d = new TestDir();
        d.Write("src/a.txt", "A");
        Assert.True((await Apply(d, Move("src/a.txt", "src/b.txt"))).IsSuccess);
        Assert.False(File.Exists(d.InRoot("src/a.txt")));
        Assert.True((await Apply(d, Move("src/", "deep/er/lib"))).IsSuccess);
        Assert.False(Directory.Exists(d.InRoot("src")));
        Assert.Equal("A", File.ReadAllText(d.InRoot("deep/er/lib/b.txt")));
    }

    [Fact]
    public async Task Deletes_files_empty_directories_and_with_recursive_full_ones()
    {
        using var d = new TestDir();
        d.Write("a.txt", "A");
        d.Write("full/b.txt", "B");
        Directory.CreateDirectory(d.InRoot("empty"));
        Assert.True((await Apply(d, Delete("a.txt"))).IsSuccess);
        Assert.True((await Apply(d, Delete("empty"))).IsSuccess);
        await Refused(d, Delete("full"), "file.directory_not_empty");
        Assert.True((await Apply(d, Delete("full", recursive: true))).IsSuccess);
        Assert.Empty(Directory.GetFileSystemEntries(d.Root));
    }

    [Fact]
    public async Task An_existing_file_is_replaced_only_with_overwrite_and_a_directory_never()
    {
        using var d = new TestDir();
        d.Write("a.txt", "A");
        d.Write("b.txt", "B");
        d.Write("dir/c.txt", "C");
        await Refused(d, Copy("a.txt", "b.txt"), "file.exists");
        await Refused(d, Move("a.txt", "b.txt"), "file.exists");
        await Refused(d, Move("a.txt", "dir", overwrite: true), "file.exists");
        await Refused(d, Copy("dir", "a.txt", overwrite: true), "file.exists");
        var r = await Apply(d, Copy("a.txt", "b.txt", overwrite: true));
        Assert.True(r.Value.Overwrites);
        Assert.Equal("A", File.ReadAllText(d.InRoot("b.txt")));
        Assert.True((await Apply(d, Move("b.txt", "dir/c.txt", overwrite: true))).IsSuccess);
        Assert.Equal("A", File.ReadAllText(d.InRoot("dir/c.txt")));
    }

    [Fact]
    public async Task Refuses_impossible_and_protected_operations()
    {
        using var d = new TestDir();
        d.Write("a.txt", "A");
        d.Write("dir/c.txt", "C");
        d.Write(".git/config", "g");
        d.Write(".ass/state", "s");
        d.Write("nested/deep/.git/HEAD", "h");
        await Refused(d, Delete("nope"), "file.not_found");
        await Refused(d, Move("a.txt", "./a.txt"), "path.same");
        await Refused(d, Copy("dir", "dir/sub"), "path.inside_source");
        await Refused(d, Move("dir", "dir/sub/x"), "path.inside_source");
        foreach (var root in new[] { ".", "./", "dir/..", })
            await Refused(d, Delete(root, recursive: true), "path.protected");
        await Refused(d, Delete(d.Root, recursive: true), "path.outside_root");
        await Refused(d, Delete(".git", recursive: true), "path.protected");
        await Refused(d, Delete(".ass/state"), "path.protected");
        await Refused(d, Move("a.txt", ".git/hooks/x"), "path.protected");
        await Refused(d, Delete("nested", recursive: true), "path.protected");
        await Refused(d, Move("nested", "other"), "path.protected");
        await Refused(d, Copy("nested", "other"), "path.protected");
    }

    [Fact]
    public async Task Nothing_outside_the_workspace_is_reached()
    {
        using var d = new TestDir();
        d.Write("a.txt", "A");
        var secret = Path.Combine(d.Outside, "s.txt");
        File.WriteAllText(secret, "secret");
        await Refused(d, Copy("../outside/s.txt", "s.txt"), "path.outside_root");
        await Refused(d, Copy("a.txt", "../outside/x.txt"), "path.outside_root");
        await Refused(d, Move("a.txt", secret, overwrite: true), "path.outside_root");
        await Refused(d, Delete(secret), "path.outside_root");
        if (OperatingSystem.IsWindows()) return;

        Directory.CreateSymbolicLink(d.InRoot("out"), d.Outside);
        File.CreateSymbolicLink(d.InRoot("s.lnk"), secret);
        await Refused(d, Delete("out/s.txt"), "path.outside_root");
        await Refused(d, Copy("a.txt", "out/x.txt"), "path.outside_root");
        await Refused(d, Copy("s.lnk", "stolen.txt"), "path.outside_root");
        await Refused(d, Copy("a.txt", "s.lnk", overwrite: true), "file.exists");   // would write through the link
    }

    [Fact]
    public async Task A_symbolic_link_is_moved_and_deleted_as_a_link()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        File.WriteAllText(Path.Combine(d.Outside, "s.txt"), "secret");
        d.Write("dir/keep.txt", "K");
        d.Write("holder/x.txt", "X");
        Directory.CreateSymbolicLink(d.InRoot("lnk"), d.InRoot("dir"));
        Directory.CreateSymbolicLink(d.InRoot("holder/out"), d.Outside);

        Assert.True((await Apply(d, Move("lnk", "lnk2"))).IsSuccess);
        Assert.True((await Apply(d, Delete("lnk2/", recursive: true))).IsSuccess);
        Assert.Equal("K", File.ReadAllText(d.InRoot("dir/keep.txt")));

        File.CreateSymbolicLink(d.InRoot("dangling"), "gone.txt");
        Assert.True((await Apply(d, Move("dangling", "dangling2"))).IsSuccess);
        Assert.Equal("gone.txt", new FileInfo(d.InRoot("dangling2")).LinkTarget);
        Assert.True((await Apply(d, Delete("dangling2"))).IsSuccess);
        Assert.Null(new FileInfo(d.InRoot("dangling2")).LinkTarget);

        Assert.True((await Apply(d, Copy("holder", "copy"))).IsSuccess);
        Assert.Equal(d.Outside, new DirectoryInfo(d.InRoot("copy/out")).LinkTarget);
        Assert.True((await Apply(d, Delete("holder", recursive: true))).IsSuccess);
        Assert.True((await Apply(d, Delete("copy", recursive: true))).IsSuccess);
        Assert.True(File.Exists(Path.Combine(d.Outside, "s.txt")));
    }

    [Fact]
    public async Task Creates_directories_but_never_over_something_existing()
    {
        using var d = new TestDir();
        d.Write("a.txt", "A");
        PathOperation Create(string p) => new(PathOperationKind.CreateDirectory, p);
        Assert.True((await Apply(d, Create("x/y"))).IsSuccess);
        Assert.True(Directory.Exists(d.InRoot("x/y")));
        await Refused(d, Create("x"), "file.exists");
        await Refused(d, Create("a.txt"), "file.exists");
        await Refused(d, Create("a.txt/sub"), "file.create_failed", previewSucceeds: true);
        await Refused(d, Create(".git/x"), "path.protected");
        await Refused(d, Create("../outside/x"), "path.outside_root");
    }

    [Fact]
    public async Task Lists_a_directory_with_ignored_hidden_and_empty_entries()
    {
        using var d = new TestDir();
        d.Write(".gitignore", "*.env\n/gen/\n");
        d.Write("src/.gitignore", "!keep.env\n");
        d.Write("src/b.txt", "BB");
        d.Write("src/x.env", "x");
        d.Write("src/keep.env", "k");
        d.Write("src/bin/o.dll", "o");
        d.Write("gen/a.txt", "a");
        Directory.CreateDirectory(d.InRoot("src/empty"));
        var sut = new PathOperationsService(d.Workspace());
        var r = (await sut.ListAsync("src/", Ct)).Value;
        Assert.Equal(("src", 6), (r.Path, r.Total));
        Assert.Equal(["bin", "empty", ".gitignore", "b.txt", "keep.env", "x.env"], r.Entries.Select(e => e.Name));
        Assert.Equal(["bin", "x.env"], r.Entries.Where(e => e.Ignored).Select(e => e.Name));
        Assert.Equal(["empty"], r.Entries.Where(e => e.IsEmptyDirectory).Select(e => e.Name));
        Assert.Equal(2, r.Entries.Single(e => e.Name == "b.txt").Size);
        Assert.True((await sut.ListAsync("gen", Ct)).Value.Entries.Single().Ignored);
        Assert.Equal(".", (await sut.ListAsync(null, Ct)).Value.Path);
        Assert.Equal("file.not_directory", (await sut.ListAsync("src/b.txt", Ct)).Error?.Code);
        Assert.Equal("file.not_found", (await sut.ListAsync("nope", Ct)).Error?.Code);
        Assert.Equal("path.outside_root", (await sut.ListAsync("..", Ct)).Error?.Code);
    }

    [Fact]
    public async Task Preview_changes_nothing_and_counts_files_undo_cannot_restore()
    {
        using var d = new TestDir();
        d.Write(".gitignore", "*.env\n");
        d.Write("cfg/a.txt", "A");
        d.Write("cfg/b.env", "B");
        d.Write("top.env", "T");
        d.Write("new.txt", "N");
        var sut = new PathOperationsService(d.Workspace());
        async Task<int> Risk(PathOperation o) => (await sut.PreviewAsync(o, Ct)).Value.NotInCheckpoint;

        Assert.Equal(1, await Risk(Delete("cfg", recursive: true)));
        Assert.Equal(1, await Risk(Move("cfg", "cfg2")));
        Assert.Equal(0, await Risk(Delete("cfg/a.txt")));
        Assert.Equal(1, await Risk(Delete("top.env")));
        Assert.Equal(0, await Risk(Copy("cfg", "cfg2")));
        Assert.Equal(1, await Risk(Copy("new.txt", "top.env", overwrite: true)));
        Assert.Equal(2, await Risk(Move("cfg/b.env", "top.env", overwrite: true)));
        Assert.True(File.Exists(d.InRoot("cfg/b.env")));
        Assert.Equal("T", File.ReadAllText(d.InRoot("top.env")));
    }
}
