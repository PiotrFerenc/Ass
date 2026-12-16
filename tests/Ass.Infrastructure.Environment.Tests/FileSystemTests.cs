using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

public class FileSystemTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Read_supports_offset_limit_and_truncation()
    {
        using var d = new TestDir();
        d.Write("a.txt", string.Join('\n', Enumerable.Range(1, 10).Select(i => "l" + i)) + "\n");
        var r = await d.Fs().ReadAsync("a.txt", 3, 2, Ct);
        Assert.True(r.IsSuccess);
        Assert.Equal("l3\nl4", r.Value.Text);
        Assert.Equal(10, r.Value.TotalLines);
        Assert.True(r.Value.Truncated);
        var all = await d.Fs().ReadAsync("a.txt", null, null, Ct);
        Assert.False(all.Value.Truncated);
    }

    [Fact]
    public async Task Read_binary_file_fails()
    {
        using var d = new TestDir();
        File.WriteAllBytes(d.InRoot("b.bin"), [1, 2, 0, 3]);
        Assert.Equal("file.binary", (await d.Fs().ReadAsync("b.bin", null, null, Ct)).Error?.Code);
    }

    [Fact]
    public async Task Read_missing_and_outside_fail_with_codes()
    {
        using var d = new TestDir();
        Assert.Equal("file.not_found", (await d.Fs().ReadAsync("nope", null, null, Ct)).Error?.Code);
        Assert.Equal("path.outside_root", (await d.Fs().ReadAsync("../outside/x", null, null, Ct)).Error?.Code);
    }

    [Fact]
    public async Task Write_creates_directories_and_leaves_no_temp_files()
    {
        using var d = new TestDir();
        var r = await d.Fs().WriteAsync("x/y/z.txt", "hello\n", Ct);
        Assert.True(r.IsSuccess);
        Assert.Equal("hello\n", File.ReadAllText(d.InRoot("x/y/z.txt")));
        Assert.Empty(Directory.GetFiles(d.InRoot("x/y"), "*.tmp"));
    }

    [Fact]
    public async Task Write_preserves_bom_and_crlf_of_existing_file()
    {
        using var d = new TestDir();
        File.WriteAllBytes(d.InRoot("w.txt"), [.. new byte[] { 0xEF, 0xBB, 0xBF }, .. System.Text.Encoding.UTF8.GetBytes("a\r\nb\r\n")]);
        Assert.True((await d.Fs().WriteAsync("w.txt", "x\ny\nz\n", Ct)).IsSuccess);
        var bytes = File.ReadAllBytes(d.InRoot("w.txt"));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        Assert.Equal("x\r\ny\r\nz\r\n", System.Text.Encoding.UTF8.GetString(bytes[3..]));
    }

    [Fact]
    public async Task Write_new_file_has_no_bom()
    {
        using var d = new TestDir();
        await d.Fs().WriteAsync("n.txt", "é", Ct);
        Assert.Equal([0xC3, 0xA9], File.ReadAllBytes(d.InRoot("n.txt")));
    }

    [Theory]
    [InlineData(".git/config")]
    [InlineData(".ass/settings.json")]
    public async Task Write_to_protected_is_denied(string p)
    {
        using var d = new TestDir();
        Assert.Equal("path.protected", (await d.Fs().WriteAsync(p, "x", Ct)).Error?.Code);
    }

    [Fact]
    public async Task Write_through_symlink_escape_is_denied_and_nothing_is_written()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        Directory.CreateSymbolicLink(d.InRoot("esc"), d.Outside);
        var r = await d.Fs().WriteAsync("esc/pwned.txt", "x", Ct);
        Assert.Equal("path.outside_root", r.Error?.Code);
        Assert.False(File.Exists(Path.Combine(d.Outside, "pwned.txt")));
    }

    [Fact]
    public async Task Preview_write_does_not_modify_file()
    {
        using var d = new TestDir(); d.Write("p.txt", "a\nb\n");
        var r = await d.Fs().PreviewWriteAsync("p.txt", "a\nc\n", Ct);
        Assert.True(r.IsSuccess);
        Assert.Equal((1, 1), (r.Value.Added, r.Value.Removed));
        Assert.Equal("a\nb\n", File.ReadAllText(d.InRoot("p.txt")));
    }

    [Fact]
    public async Task Edit_replaces_single_occurrence_and_returns_diff()
    {
        using var d = new TestDir(); d.Write("e.cs", "class A {}\nclass B {}\n");
        var r = await d.Fs().EditAsync("e.cs", "class B {}", "class C {}", false, Ct);
        Assert.True(r.IsSuccess);
        Assert.Contains("+class C {}", r.Value.UnifiedDiff);
        Assert.Equal("class A {}\nclass C {}\n", File.ReadAllText(d.InRoot("e.cs")));
    }

    [Fact]
    public async Task Edit_ambiguous_unless_replace_all()
    {
        using var d = new TestDir(); d.Write("e.txt", "foo foo foo");
        var amb = await d.Fs().EditAsync("e.txt", "foo", "bar", false, Ct);
        Assert.Equal("edit.ambiguous", amb.Error?.Code);
        Assert.Equal("foo foo foo", File.ReadAllText(d.InRoot("e.txt")));
        Assert.True((await d.Fs().EditAsync("e.txt", "foo", "bar", true, Ct)).IsSuccess);
        Assert.Equal("bar bar bar", File.ReadAllText(d.InRoot("e.txt")));
    }

    [Fact]
    public async Task Edit_not_found_and_invalid()
    {
        using var d = new TestDir(); d.Write("e.txt", "abc");
        Assert.Equal("edit.not_found", (await d.Fs().EditAsync("e.txt", "zzz", "y", false, Ct)).Error?.Code);
        Assert.Equal("edit.invalid", (await d.Fs().EditAsync("e.txt", "", "y", false, Ct)).Error?.Code);
        Assert.Equal("edit.invalid", (await d.Fs().EditAsync("e.txt", "abc", "abc", false, Ct)).Error?.Code);
    }

    [Fact]
    public async Task Edit_matches_lf_oldtext_against_crlf_file_and_keeps_crlf()
    {
        using var d = new TestDir(); File.WriteAllText(d.InRoot("c.txt"), "a\r\nb\r\nc\r\n");
        Assert.True((await d.Fs().EditAsync("c.txt", "a\nb", "x\ny", false, Ct)).IsSuccess);
        Assert.Equal("x\r\ny\r\nc\r\n", File.ReadAllText(d.InRoot("c.txt")));
    }

    [Fact]
    public async Task Preview_edit_matches_edit_diff_and_does_not_write()
    {
        using var d = new TestDir(); d.Write("e.txt", "one\ntwo\n");
        var p = await d.Fs().PreviewEditAsync("e.txt", "two", "2", false, Ct);
        Assert.Equal("one\ntwo\n", File.ReadAllText(d.InRoot("e.txt")));
        var e = await d.Fs().EditAsync("e.txt", "two", "2", false, Ct);
        Assert.Equal(p.Value.UnifiedDiff, e.Value.UnifiedDiff);
    }

    [Fact]
    public async Task Glob_respects_gitignore_and_default_ignores()
    {
        using var d = new TestDir();
        d.Write(".gitignore", "*.log\nbuild/\n!keep.log\n/rootonly.txt\n");
        d.Write("a.cs", ""); d.Write("sub/b.cs", ""); d.Write("x.log", ""); d.Write("keep.log", "");
        d.Write("build/o.cs", ""); d.Write("bin/o.cs", ""); d.Write("obj/o.cs", ""); d.Write(".git/c.cs", "");
        d.Write("rootonly.txt", ""); d.Write("sub/rootonly.txt", "");
        var all = (await d.Fs().GlobAsync("**/*", Ct)).Value.Select(m => m.Path).ToList();
        Assert.Contains("a.cs", all); Assert.Contains("sub/b.cs", all); Assert.Contains("keep.log", all);
        Assert.Contains("sub/rootonly.txt", all);
        Assert.DoesNotContain("x.log", all); Assert.DoesNotContain("build/o.cs", all); Assert.DoesNotContain("bin/o.cs", all);
        Assert.DoesNotContain("obj/o.cs", all); Assert.DoesNotContain(".git/c.cs", all); Assert.DoesNotContain("rootonly.txt", all);
    }

    [Fact]
    public async Task Glob_patterns_and_nested_gitignore()
    {
        using var d = new TestDir();
        d.Write("a.cs", ""); d.Write("sub/b.cs", ""); d.Write("sub/c.txt", ""); d.Write("sub/.gitignore", "b.cs\n");
        var cs = (await d.Fs().GlobAsync("**/*.cs", Ct)).Value.Select(m => m.Path).ToList();
        Assert.Equal(["a.cs"], cs);
        var sub = (await d.Fs().GlobAsync("sub/*.txt", Ct)).Value.Select(m => m.Path).ToList();
        Assert.Equal(["sub/c.txt"], sub);
    }

    [Fact]
    public async Task Glob_rejects_dotdot()
    {
        using var d = new TestDir();
        Assert.Equal("path.outside_root", (await d.Fs().GlobAsync("../**", Ct)).Error?.Code);
    }

    [Fact]
    public async Task Glob_does_not_follow_symlinks_outside()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        File.WriteAllText(Path.Combine(d.Outside, "s.cs"), "");
        Directory.CreateSymbolicLink(d.InRoot("esc"), d.Outside);
        Assert.Empty((await d.Fs().GlobAsync("**/*.cs", Ct)).Value);
    }

    [Fact]
    public async Task Grep_finds_matches_skips_ignored_and_binary_and_caps()
    {
        using var d = new TestDir();
        d.Write(".gitignore", "ignored/\n");
        d.Write("a.cs", "var Needle = 1;\nother\nneedle again\n");
        d.Write("ignored/i.cs", "Needle");
        File.WriteAllBytes(d.InRoot("bin.dat"), [0, 78, 101, 101, 100, 108, 101]);
        var r = await d.Fs().GrepAsync(new GrepOptions("Needle"), Ct);
        Assert.Single(r.Value);
        Assert.Equal(("a.cs", 1), (r.Value[0].Path, r.Value[0].Line));
        var ci = await d.Fs().GrepAsync(new GrepOptions("needle", IgnoreCase: true), Ct);
        Assert.Equal(2, ci.Value.Count);
        var capped = await d.Fs().GrepAsync(new GrepOptions("needle", IgnoreCase: true, MaxResults: 1), Ct);
        Assert.Single(capped.Value);
        var filtered = await d.Fs().GrepAsync(new GrepOptions("Needle", Glob: "*.txt"), Ct);
        Assert.Empty(filtered.Value);
    }

    [Fact]
    public async Task Grep_invalid_regex_fails()
    {
        using var d = new TestDir();
        Assert.Equal("grep.invalid_pattern", (await d.Fs().GrepAsync(new GrepOptions("("), Ct)).Error?.Code);
    }
}
