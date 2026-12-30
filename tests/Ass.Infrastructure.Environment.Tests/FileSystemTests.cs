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
        var only = Assert.Single(r.Value.Matches);
        Assert.Equal(("a.cs", 1), (only.Path, only.Line));
        var ci = await d.Fs().GrepAsync(new GrepOptions("needle", IgnoreCase: true), Ct);
        Assert.Equal(2, ci.Value.Matches.Count);
        var capped = await d.Fs().GrepAsync(new GrepOptions("needle", IgnoreCase: true, MaxResults: 1), Ct);
        Assert.Single(capped.Value.Matches);
        Assert.Equal(2, capped.Value.TotalMatches);   // the cap limits what is returned, not what is counted
        var filtered = await d.Fs().GrepAsync(new GrepOptions("Needle", Glob: "*.txt"), Ct);
        Assert.Empty(filtered.Value.Matches);
    }

    [Fact]
    public async Task Grep_invalid_regex_fails()
    {
        using var d = new TestDir();
        Assert.Equal("grep.invalid_pattern", (await d.Fs().GrepAsync(new GrepOptions("("), Ct)).Error?.Code);
    }

    [Fact]
    public async Task Read_counts_lines_like_before_for_edge_shapes()
    {
        using var d = new TestDir();
        var fs = d.Fs();
        async Task<(string Text, int Total, bool Truncated)> Read(string content, int? offset = null, int? max = null)
        {
            File.WriteAllText(d.InRoot("r.txt"), content);
            var r = (await fs.ReadAsync("r.txt", offset, max, Ct)).Value;
            return (r.Text, r.TotalLines, r.Truncated);
        }
        Assert.Equal(("", 0, false), await Read(""));
        Assert.Equal(("", 1, false), await Read("\n"));
        Assert.Equal(("a", 1, false), await Read("a"));
        Assert.Equal(("a", 1, false), await Read("a\n"));
        Assert.Equal(("a\n", 2, false), await Read("a\n\n"));
        Assert.Equal(("a\nb", 2, false), await Read("a\r\nb\r\n"));
        Assert.Equal(("b\nc", 4, true), await Read("a\nb\nc\nd\n", 2, 2));
        Assert.Equal(("d", 4, false), await Read("a\nb\nc\nd", 4, 5));
        Assert.Equal(("", 4, false), await Read("a\nb\nc\nd", 9, 5));
        Assert.Equal(("a", 4, true), await Read("a\nb\nc\nd", 0, 0));       // offset and count are clamped to 1
        var longLine = new string('x', 2500);
        Assert.Equal((new string('x', 2000) + "... [line cut: 500 more characters]\nshort", 2, false), await Read(longLine + "\nshort\n"));
    }

    [Fact]
    public async Task Line_ending_detection_is_by_majority()
    {
        using var d = new TestDir();
        File.WriteAllText(d.InRoot("mostly-crlf.txt"), "a\r\nb\r\nc\nd\r\n");
        File.WriteAllText(d.InRoot("mostly-lf.txt"), "a\nb\nc\r\nd\n");
        File.WriteAllText(d.InRoot("half.txt"), "a\r\nb\n");
        Assert.True((await d.Fs().EditAsync("mostly-crlf.txt", "a", "A", false, Ct)).IsSuccess);
        Assert.True((await d.Fs().EditAsync("mostly-lf.txt", "a", "A", false, Ct)).IsSuccess);
        Assert.True((await d.Fs().EditAsync("half.txt", "a", "A", false, Ct)).IsSuccess);
        Assert.Equal("A\r\nb\r\nc\r\nd\r\n", File.ReadAllText(d.InRoot("mostly-crlf.txt")));
        Assert.Equal("A\nb\nc\nd\n", File.ReadAllText(d.InRoot("mostly-lf.txt")));
        Assert.Equal("A\nb\n", File.ReadAllText(d.InRoot("half.txt")));
    }

    [Fact]
    public async Task Edit_after_preview_returns_the_same_diff_and_a_changed_file_gets_a_fresh_one()
    {
        using var d = new TestDir(); d.Write("e.txt", "one\ntwo\nthree\n");
        var fs = d.Fs();
        var p = await fs.PreviewEditAsync("e.txt", "two", "2", false, Ct);
        var p2 = await fs.PreviewEditAsync("e.txt", "two", "2", false, Ct);
        Assert.Equal(p.Value, p2.Value);

        // The file changes between preview and apply: the diff must describe the new content, not the previewed one.
        d.Write("e.txt", "zero\none\ntwo\nthree\n");
        var e = await fs.EditAsync("e.txt", "two", "2", false, Ct);
        Assert.Contains("@@ -1,4 +1,4 @@", e.Value.UnifiedDiff);
        Assert.Contains(" zero\n", e.Value.UnifiedDiff);
        Assert.Equal("zero\none\n2\nthree\n", File.ReadAllText(d.InRoot("e.txt")));

        // Same texts under another path are not confused either.
        d.Write("f.txt", "zero\none\ntwo\nthree\n");
        var f = await fs.PreviewEditAsync("f.txt", "two", "2", false, Ct);
        Assert.Equal("f.txt", f.Value.Path);
        Assert.Contains("+++ b/f.txt", f.Value.UnifiedDiff);
    }

    [Fact]
    public async Task Grep_anchor_matches_first_line_of_a_file_with_bom()
    {
        using var d = new TestDir();
        File.WriteAllBytes(d.InRoot("bom.cs"), [0xEF, 0xBB, 0xBF, .. "using System;\nclass A {}\n"u8]);
        var r = await d.Fs().GrepAsync(new GrepOptions("^using"), Ct);
        var m = Assert.Single(r.Value.Matches);
        Assert.Equal(("bom.cs", 1, "using System;"), (m.Path, m.Line, m.Text));     // and the BOM is not part of the reported text
        // A file that is only a BOM still has its one (empty) line.
        File.WriteAllBytes(d.InRoot("only-bom.txt"), [0xEF, 0xBB, 0xBF]);
        Assert.Equal(["only-bom.txt"], (await d.Fs().GrepAsync(new GrepOptions("^$", Glob: "*.txt"), Ct)).Value.Matches.Select(x => x.Path));
    }

    [Fact]
    public async Task Grep_line_numbers_line_endings_and_long_lines()
    {
        using var d = new TestDir();
        d.Write("a.txt", "one\r\ntwo\r\r\n\nfour x\n");
        d.Write("b.txt", "no newline at end x");
        d.Write("c.txt", "");
        d.Write("d.txt", new string('y', 2500) + " x\n");
        var fs = d.Fs();

        var x = (await fs.GrepAsync(new GrepOptions("x$"), Ct)).Value.Matches;
        Assert.Equal([("a.txt", 4, "four x"), ("b.txt", 1, "no newline at end x"), ("d.txt", 1, new string('y', 2000) + "...")], x.Select(m => (m.Path, m.Line, m.Text)));

        // '\r' is stripped before matching; the text after the last line feed is a line too, even when empty.
        var empty = (await fs.GrepAsync(new GrepOptions("^$"), Ct)).Value.Matches;
        Assert.Equal([("a.txt", 3), ("a.txt", 5), ("c.txt", 1), ("d.txt", 2)], empty.Select(m => (m.Path, m.Line)));
        Assert.Equal([("a.txt", 2, "two")], (await fs.GrepAsync(new GrepOptions("^two$"), Ct)).Value.Matches.Select(m => (m.Path, m.Line, m.Text)));
    }

    [Fact]
    public async Task Grep_skips_binary_and_oversized_files_and_reads_other_encodings()
    {
        using var d = new TestDir();
        var big = new byte[9 * 1024 * 1024];
        Array.Fill(big, (byte)'n');
        big[100] = 0;                                              // binary: recognised from the head alone
        File.WriteAllBytes(d.InRoot("big.bin"), big);
        var late = new byte[20_000];
        Array.Fill(late, (byte)'n');
        late[9000] = 0;                                            // a NUL after the first 8000 bytes does not make it binary
        File.WriteAllBytes(d.InRoot("late.txt"), late);
        using (var huge = File.Create(d.InRoot("huge.txt"))) huge.SetLength(10 * 1024 * 1024 + 1);
        File.WriteAllBytes(d.InRoot("latin1.txt"), [(byte)'n', 0xE9, (byte)'n', (byte)'\n']);
        File.WriteAllBytes(d.InRoot("odd.txt"), [(byte)'n', 0xE9, 0x01, (byte)'\n']);   // no known encoding: still searched, as well as it can be

        var r = (await d.Fs().GrepAsync(new GrepOptions("^n"), Ct)).Value.Matches;
        Assert.Equal(["late.txt", "latin1.txt", "odd.txt"], r.Select(m => m.Path));
        Assert.Equal("nén", r[1].Text);
    }

    [Fact]
    public async Task Grep_parallel_scan_gives_the_same_matches_order_and_caps_as_sequential()
    {
        using var d = new TestDir();
        var rnd = new Random(7);
        for (var i = 0; i < 120; i++)
        {
            var lines = Enumerable.Range(0, rnd.Next(0, 40)).Select(n => rnd.Next(4) == 0 ? $"hit {i} {n}" : $"miss {n}");
            d.Write($"d{i % 7}/s{i % 3}/f{i:000}.txt", string.Join('\n', lines));
        }
        d.Write("d3/.gitignore", "s1/\n");
        var fs = d.Fs();
        var before = FileSystemService.GrepParallelism;
        try
        {
            foreach (var options in new[] { new GrepOptions("hit"), new GrepOptions("hit", MaxResults: 1), new GrepOptions("hit", MaxResults: 37), new GrepOptions("HIT \\d+ 1", IgnoreCase: true),
                         new GrepOptions("hit", Glob: "d2/**/*.txt", MaxResults: 5000), new GrepOptions("nothing matches this") })
            {
                FileSystemService.GrepParallelism = 1;
                var sequential = (await fs.GrepAsync(options, Ct)).Value.Matches;
                foreach (var dop in new[] { 2, 4, 8 })
                {
                    FileSystemService.GrepParallelism = dop;
                    for (var round = 0; round < 3; round++)
                        Assert.Equal(sequential, (await fs.GrepAsync(options, Ct)).Value.Matches);
                }
            }
            FileSystemService.GrepParallelism = 1;
            var all = (await fs.GrepAsync(new GrepOptions("hit", MaxResults: 5000), Ct)).Value.Matches;
            Assert.True(all.Count > 200);
            Assert.DoesNotContain(all, m => m.Path.StartsWith("d3/s1/"));
            // Walk order: by directory, then name; lines ascending within a file.
            var ordered = all.OrderBy(m => m.Path, StringComparer.Ordinal).ThenBy(m => m.Line).ToList();
            Assert.Equal(ordered, all);
        }
        finally { FileSystemService.GrepParallelism = before; }
    }

    [Fact]
    public async Task Grep_can_be_cancelled()
    {
        using var d = new TestDir();
        for (var i = 0; i < 20; i++) d.Write($"f{i}.txt", "x\n");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => d.Fs().GrepAsync(new GrepOptions("x"), cts.Token));
    }
}
