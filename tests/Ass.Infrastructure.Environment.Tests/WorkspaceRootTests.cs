namespace Ass.Infrastructure.Environment.Tests;

public class WorkspaceRootTests
{
    [Fact]
    public void Relative_path_resolves_inside_root()
    {
        using var d = new TestDir(); var ws = d.Workspace();
        var r = ws.Resolve("src/a.cs");
        Assert.True(r.IsSuccess);
        Assert.Equal(Path.Combine(ws.RootPath, "src", "a.cs"), r.Value);
        Assert.Equal("src/a.cs", ws.ToRelative(r.Value));
    }

    [Theory]
    [InlineData("../outside/x.txt")]
    [InlineData("a/../../outside/x.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("..")]
    public void Traversal_and_absolute_escapes_are_rejected(string p)
    {
        using var d = new TestDir();
        var r = d.Workspace().Resolve(p);
        Assert.Equal("path.outside_root", r.Error?.Code);
    }

    [Fact]
    public void Dotdot_that_stays_inside_is_ok()
    {
        using var d = new TestDir();
        Assert.True(d.Workspace().Resolve("a/b/../c.txt").IsSuccess);
    }

    [Fact]
    public void Sibling_with_common_prefix_is_outside()
    {
        using var d = new TestDir();
        Directory.CreateDirectory(d.Root + "-evil");
        Assert.Equal("path.outside_root", d.Workspace().Resolve(d.Root + "-evil/x").Error?.Code);
    }

    [Fact]
    public void Symlink_to_outside_file_is_rejected()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        File.WriteAllText(Path.Combine(d.Outside, "secret"), "x");
        File.CreateSymbolicLink(d.InRoot("link"), Path.Combine(d.Outside, "secret"));
        Assert.Equal("path.outside_root", d.Workspace().Resolve("link").Error?.Code);
    }

    [Fact]
    public void Symlinked_parent_with_nonexistent_target_is_rejected()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        Directory.CreateSymbolicLink(d.InRoot("dirlink"), d.Outside);
        Assert.Equal("path.outside_root", d.Workspace().Resolve("dirlink/new/file.txt").Error?.Code);
    }

    [Fact]
    public void Dangling_symlink_pointing_outside_is_rejected()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        File.CreateSymbolicLink(d.InRoot("dangling"), Path.Combine(d.Outside, "not-yet"));
        Assert.Equal("path.outside_root", d.Workspace().Resolve("dangling").Error?.Code);
    }

    [Fact]
    public void Dotdot_after_symlink_is_applied_physically()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        Directory.CreateDirectory(Path.Combine(d.Outside, "deep"));
        Directory.CreateSymbolicLink(d.InRoot("l"), Path.Combine(d.Outside, "deep"));
        // lexically l/.. == root, physically it is the outside dir.
        Assert.Equal("path.outside_root", d.Workspace().Resolve("l/../x").Error?.Code);
    }

    [Fact]
    public void Symlink_inside_root_is_allowed()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        Directory.CreateDirectory(d.InRoot("real"));
        Directory.CreateSymbolicLink(d.InRoot("alias"), d.InRoot("real"));
        var r = d.Workspace().Resolve("alias/f.txt");
        Assert.True(r.IsSuccess);
        Assert.EndsWith(Path.Combine("real", "f.txt"), r.Value);
    }

    [Fact]
    public void Symlink_loop_is_rejected_not_hung()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        File.CreateSymbolicLink(d.InRoot("a"), d.InRoot("b"));
        File.CreateSymbolicLink(d.InRoot("b"), d.InRoot("a"));
        Assert.True(d.Workspace().Resolve("a").IsFailure);
    }

    [Theory]
    [InlineData(".git/config")]
    [InlineData(".git/hooks/pre-commit")]
    [InlineData(".ass/settings.json")]
    [InlineData("sub/.git/HEAD")]
    public void Writes_to_protected_locations_are_denied_but_reads_resolve(string p)
    {
        using var d = new TestDir(); var ws = d.Workspace();
        Assert.Equal("path.protected", ws.ResolveForWrite(p).Error?.Code);
        Assert.True(ws.Resolve(p).IsSuccess);
    }

    [Theory]
    [InlineData(".ass/plans/plan.md")]
    [InlineData(".ass/plans/sub/notes.md")]
    public void The_plans_folder_under_ass_is_writable(string p)
    {
        using var d = new TestDir(); var ws = d.Workspace();
        Assert.True(ws.ResolveForWrite(p).IsSuccess);
    }

    [Theory]
    [InlineData(".ass/plans")]                     // the folder itself is not a file target
    [InlineData(".ass/planss/x.md")]
    [InlineData(".ass/plans/../memory/x.md")]
    [InlineData(".ass/plans/.git/config")]
    [InlineData(".ass/memory/x.md")]
    public void Nothing_else_under_ass_becomes_writable(string p)
    {
        using var d = new TestDir(); var ws = d.Workspace();
        Assert.Equal("path.protected", ws.ResolveForWrite(p).Error?.Code);
    }

    [Fact]
    public void Empty_and_nul_paths_are_invalid()
    {
        using var d = new TestDir(); var ws = d.Workspace();
        Assert.True(ws.Resolve("").IsFailure);
        Assert.True(ws.Resolve("a\0b").IsFailure);
    }
}
