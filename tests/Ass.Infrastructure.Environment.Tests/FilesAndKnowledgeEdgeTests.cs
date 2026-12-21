using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

public class FileSystemEdgeTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static bool Root => System.Environment.UserName == "root";

    [Fact]
    public async Task Text_that_is_not_utf8_is_refused_for_reading_editing_and_overwriting_and_is_left_untouched()
    {
        using var d = new TestDir();
        byte[] latin1 = [(byte)'c', (byte)'a', (byte)'f', 0xE9, (byte)'\n'];       // "café" in Latin-1: no NUL, invalid UTF-8
        File.WriteAllBytes(d.InRoot("latin1.txt"), latin1);
        var fs = d.Fs();

        var read = await fs.ReadAsync("latin1.txt", null, null, Ct);
        Assert.Equal("file.binary", read.Error?.Code);
        Assert.Contains("not valid UTF-8", read.Error!.Message);
        // Rewriting it would silently replace the bytes we could not decode.
        Assert.Equal("file.binary", (await fs.EditAsync("latin1.txt", "caf", "tea", false, Ct)).Error?.Code);
        Assert.Equal("file.binary", (await fs.WriteAsync("latin1.txt", "new", Ct)).Error?.Code);
        Assert.Equal("file.binary", (await fs.PreviewWriteAsync("latin1.txt", "new", Ct)).Error?.Code);
        Assert.Equal(latin1, File.ReadAllBytes(d.InRoot("latin1.txt")));
    }

    [Fact]
    public async Task Directories_are_not_files_for_reading_writing_or_editing()
    {
        using var d = new TestDir();
        Directory.CreateDirectory(d.InRoot("dir"));
        var fs = d.Fs();
        Assert.Equal("file.is_directory", (await fs.ReadAsync("dir", null, null, Ct)).Error?.Code);
        Assert.Equal("file.is_directory", (await fs.ReadAsync(".", null, null, Ct)).Error?.Code);
        Assert.Equal("file.is_directory", (await fs.WriteAsync("dir", "x", Ct)).Error?.Code);
        Assert.Equal("file.is_directory", (await fs.PreviewWriteAsync("dir", "x", Ct)).Error?.Code);
        Assert.Equal("file.is_directory", (await fs.EditAsync("dir", "a", "b", false, Ct)).Error?.Code);
        Assert.Equal("file.not_found", (await fs.EditAsync("dir/missing.txt", "a", "b", false, Ct)).Error?.Code);
        Assert.Equal("file.not_found", (await fs.PreviewEditAsync("missing.txt", "a", "b", false, Ct)).Error?.Code);
        Assert.Empty(Directory.GetFileSystemEntries(d.InRoot("dir")));
    }

    [Fact]
    public async Task Edits_of_protected_or_outside_files_are_refused_before_anything_is_read()
    {
        using var d = new TestDir();
        d.Write(".git/config", "[core]\n");
        File.WriteAllText(Path.Combine(d.Outside, "o.txt"), "core");
        var fs = d.Fs();
        Assert.Equal("path.protected", (await fs.EditAsync(".git/config", "core", "x", false, Ct)).Error?.Code);
        Assert.Equal("path.protected", (await fs.PreviewEditAsync(".git/config", "core", "x", false, Ct)).Error?.Code);
        Assert.Equal("path.protected", (await fs.PreviewWriteAsync(".ass/settings.json", "{}", Ct)).Error?.Code);
        Assert.Equal("path.outside_root", (await fs.EditAsync("../outside/o.txt", "core", "x", true, Ct)).Error?.Code);
        Assert.Equal("path.outside_root", (await fs.PreviewWriteAsync("../outside/new.txt", "x", Ct)).Error?.Code);
        Assert.Equal("[core]\n", File.ReadAllText(d.InRoot(".git/config")));
        Assert.Equal("core", File.ReadAllText(Path.Combine(d.Outside, "o.txt")));
        Assert.Equal(["o.txt"], Directory.GetFileSystemEntries(d.Outside).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_write_that_cannot_be_completed_reports_failure_and_leaves_the_old_content_and_no_temp_file()
    {
        if (OperatingSystem.IsWindows() || Root) return;
        using var d = new TestDir();
        d.Write("locked/a.txt", "old\n");
        d.Write("blocker", "a file where a directory is needed");
        var fs = d.Fs();
        File.SetUnixFileMode(d.InRoot("locked"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Equal("file.write_failed", (await fs.WriteAsync("locked/a.txt", "new\n", Ct)).Error?.Code);
            Assert.Equal("file.write_failed", (await fs.EditAsync("locked/a.txt", "old", "new", false, Ct)).Error?.Code);
            Assert.Equal("file.write_failed", (await fs.WriteAsync("locked/b.txt", "new\n", Ct)).Error?.Code);
            Assert.Equal("old\n", File.ReadAllText(d.InRoot("locked/a.txt")));
            Assert.Equal(["a.txt"], Directory.GetFileSystemEntries(d.InRoot("locked")).Select(Path.GetFileName));
        }
        finally { File.SetUnixFileMode(d.InRoot("locked"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }

        Assert.Equal("file.write_failed", (await fs.WriteAsync("blocker/sub/x.txt", "new\n", Ct)).Error?.Code);
        Assert.Equal("a file where a directory is needed", File.ReadAllText(d.InRoot("blocker")));
    }

    [Fact]
    public async Task Overwriting_keeps_the_permissions_of_the_existing_file()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        d.Write("run.sh", "#!/bin/sh\necho 1\n");
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        File.SetUnixFileMode(d.InRoot("run.sh"), mode);
        var fs = d.Fs();
        Assert.True((await fs.WriteAsync("run.sh", "#!/bin/sh\necho 2\n", Ct)).IsSuccess);
        Assert.Equal(mode, File.GetUnixFileMode(d.InRoot("run.sh")));
        Assert.True((await fs.EditAsync("run.sh", "echo 2", "echo 3", false, Ct)).IsSuccess);
        Assert.Equal(mode, File.GetUnixFileMode(d.InRoot("run.sh")));
        Assert.Equal("#!/bin/sh\necho 3\n", File.ReadAllText(d.InRoot("run.sh")));
    }

    [Fact]
    public async Task Edit_with_crlf_arguments_and_replace_all_keeps_the_files_own_line_endings_and_bom()
    {
        using var d = new TestDir();
        File.WriteAllBytes(d.InRoot("a.txt"), [0xEF, 0xBB, 0xBF, .. "x = 1\r\ny = 1\r\nx = 1\r\n"u8]);
        var diff = await d.Fs().EditAsync("a.txt", "x = 1\r\n", "x = 2\r\nz = 0\r\n", true, Ct);
        Assert.Equal((4, 2), (diff.Value.Added, diff.Value.Removed));
        Assert.Equal([0xEF, 0xBB, 0xBF, .. "x = 2\r\nz = 0\r\ny = 1\r\nx = 2\r\nz = 0\r\n"u8], File.ReadAllBytes(d.InRoot("a.txt")));

        // overlapping candidates are counted like a left-to-right replacement: "aaa" holds "aa" once
        d.Write("b.txt", "aaa\n");
        Assert.True((await d.Fs().EditAsync("b.txt", "aa", "b", false, Ct)).IsSuccess);
        Assert.Equal("ba\n", File.ReadAllText(d.InRoot("b.txt")));
    }

    [Fact]
    public async Task Read_window_beyond_the_end_is_empty_and_long_lines_are_clipped()
    {
        using var d = new TestDir();
        d.Write("a.txt", "one\n" + new string('x', 2500) + "\nthree");
        var fs = d.Fs();
        var beyond = (await fs.ReadAsync("a.txt", 10, 5, Ct)).Value;
        Assert.Equal(("", 3, false), (beyond.Text, beyond.TotalLines, beyond.Truncated));
        var clipped = (await fs.ReadAsync("a.txt", 2, 1, Ct)).Value;
        Assert.Equal(new string('x', 2000) + "...", clipped.Text);
        Assert.True(clipped.Truncated);
        // non-positive offset and limit are read as 1
        var first = (await fs.ReadAsync("a.txt", -3, 0, Ct)).Value;
        Assert.Equal(("one", true), (first.Text, first.Truncated));
        var empty = (await fs.ReadAsync(WriteEmpty(d), null, null, Ct)).Value;
        Assert.Equal(("", 0, false), (empty.Text, empty.TotalLines, empty.Truncated));
    }

    private static string WriteEmpty(TestDir d) { d.Write("empty.txt", ""); return "empty.txt"; }

    [Fact]
    public async Task Glob_and_grep_reject_empty_invalid_and_escaping_patterns()
    {
        using var d = new TestDir();
        d.Write("a.cs", "class A {}\n");
        var fs = d.Fs();
        Assert.Equal("glob.invalid", (await fs.GlobAsync("  ", Ct)).Error?.Code);
        Assert.Equal("glob.invalid", (await fs.GlobAsync("[z-a].cs", Ct)).Error?.Code);
        Assert.Equal("path.outside_root", (await fs.GrepAsync(new GrepOptions("class", "../**/*.cs"), Ct)).Error?.Code);
        Assert.Equal("glob.invalid", (await fs.GrepAsync(new GrepOptions("class", "[z-a].cs"), Ct)).Error?.Code);
        // a blank glob is no filter, and the result cap has a floor of one
        Assert.Equal(["a.cs"], (await fs.GrepAsync(new GrepOptions("class", " "), Ct)).Value.Select(m => m.Path));
        d.Write("b.cs", "class B {}\nclass C {}\n");
        Assert.Single((await fs.GrepAsync(new GrepOptions("class", null, false, 0), Ct)).Value);
        Assert.Single((await fs.GrepAsync(new GrepOptions("class", null, false, -5), Ct)).Value);
    }

    [Fact]
    public async Task Glob_forms_with_leading_slash_dot_slash_backslashes_classes_and_escapes()
    {
        using var d = new TestDir();
        foreach (var f in new[] { "a.cs", "b.cs", "c.txt", "src/a.cs", "src/deep/d.cs", "src/[x].cs", "src/x.cs" }) d.Write(f, "x");
        var fs = d.Fs();
        async Task<string[]> Glob(string p) => [.. (await fs.GlobAsync(p, Ct)).Value.Select(m => m.Path).Order(StringComparer.Ordinal)];

        Assert.Equal(["src/[x].cs", "src/a.cs", "src/x.cs"], await Glob("/src/*.cs"));
        Assert.Equal(["src/[x].cs", "src/a.cs", "src/x.cs"], await Glob("./src/*.cs"));
        Assert.Equal(["src/[x].cs", "src/a.cs", "src/x.cs"], await Glob("src\\*.cs"));
        Assert.Equal(["a.cs", "src/a.cs"], await Glob("a.cs"));                       // a bare name matches at any depth
        Assert.Equal(["a.cs", "b.cs", "src/a.cs"], await Glob("[ab].cs"));
        Assert.Equal(["src/deep/d.cs", "src/x.cs"], await Glob("[!ab[].cs"));
        Assert.Equal(["a.cs", "b.cs", "src/a.cs", "src/deep/d.cs", "src/x.cs"], await Glob("?.cs"));
        Assert.Equal(["src/[x].cs"], await Glob("src/[[]x[]].cs"));                    // a literal bracket is written as a class
        Assert.Equal(["src/deep/d.cs"], await Glob("src/**/d.cs"));
        Assert.Equal(["src/deep/d.cs"], await Glob("src/de**"));
        Assert.Empty(await Glob("src/[x.cs"));                                         // an unclosed '[' is a literal character
    }

    [Fact]
    public async Task Unreadable_files_and_directories_are_skipped_by_glob_and_grep_instead_of_failing_the_search()
    {
        if (OperatingSystem.IsWindows() || Root) return;
        using var d = new TestDir();
        d.Write("ok.txt", "needle\n");
        d.Write("secret.txt", "needle\n");
        d.Write("closed/inner.txt", "needle\n");
        File.SetUnixFileMode(d.InRoot("secret.txt"), UnixFileMode.None);
        File.SetUnixFileMode(d.InRoot("closed"), UnixFileMode.None);
        try
        {
            var fs = d.Fs();
            Assert.Equal(["ok.txt"], (await fs.GrepAsync(new GrepOptions("needle"), Ct)).Value.Select(m => m.Path));
            Assert.Equal(["ok.txt", "secret.txt"], (await fs.GlobAsync("*.txt", Ct)).Value.Select(m => m.Path).Order(StringComparer.Ordinal));
        }
        finally
        {
            File.SetUnixFileMode(d.InRoot("closed"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(d.InRoot("secret.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void Text_reader_refuses_missing_oversized_and_binary_files_and_strips_the_bom()
    {
        using var d = new TestDir();
        File.WriteAllBytes(d.InRoot("bom.txt"), [0xEF, 0xBB, 0xBF, .. "héllo"u8]);
        File.WriteAllBytes(d.InRoot("bin.dat"), [1, 2, 0, 3]);
        File.WriteAllBytes(d.InRoot("late-nul.txt"), [.. Enumerable.Repeat((byte)'a', TextFileReader.BinaryProbeBytes), 0, (byte)'b']);
        File.WriteAllBytes(d.InRoot("empty.txt"), []);

        Assert.True(TextFileReader.TryRead(d.InRoot("bom.txt"), 100, out var chars, out var length));
        Assert.Equal("héllo", new string(chars, 0, length));
        System.Buffers.ArrayPool<char>.Shared.Return(chars);

        Assert.True(TextFileReader.TryRead(d.InRoot("empty.txt"), 100, out chars, out length));
        Assert.Equal(0, length);
        System.Buffers.ArrayPool<char>.Shared.Return(chars);

        // only the first bytes are probed for NUL: a later one does not make the file binary
        Assert.True(TextFileReader.TryRead(d.InRoot("late-nul.txt"), 1_000_000, out chars, out length));
        Assert.Equal(TextFileReader.BinaryProbeBytes + 2, length);
        Assert.Equal('b', chars[length - 1]);
        System.Buffers.ArrayPool<char>.Shared.Return(chars);

        Assert.False(TextFileReader.TryRead(d.InRoot("bin.dat"), 100, out _, out length));
        Assert.Equal(0, length);
        Assert.False(TextFileReader.TryRead(d.InRoot("bom.txt"), 4, out _, out _));           // larger than the limit
        Assert.False(TextFileReader.TryRead(d.InRoot("missing.txt"), 100, out _, out _));
        Assert.False(TextFileReader.TryRead(d.Root, 100, out _, out _));                      // a directory
    }
}

public class GitIgnoreEdgeTests
{
    [Fact]
    public void Load_returns_null_for_a_missing_or_unreadable_file_and_rules_for_a_real_one()
    {
        using var d = new TestDir();
        Assert.Null(GitIgnore.Load(d.InRoot(".gitignore")));
        Directory.CreateDirectory(d.InRoot("dir.gitignore"));
        Assert.Null(GitIgnore.Load(d.InRoot("dir.gitignore")));                      // a directory with that name is not rules
        d.Write(".gitignore", "*.log\n!keep.log\n");
        var ig = GitIgnore.Load(d.InRoot(".gitignore"))!;
        Assert.True(ig.Match("a.log", false));
        Assert.False(ig.Match("keep.log", false));
        Assert.Null(ig.Match("a.txt", false));

        if (OperatingSystem.IsWindows() || System.Environment.UserName == "root") return;
        File.SetUnixFileMode(d.InRoot(".gitignore"), UnixFileMode.None);
        try
        {
            Assert.Null(GitIgnore.Load(d.InRoot(".gitignore")));
            Assert.Null(GitIgnoreCache.Get(d.InRoot(".gitignore")));
            Assert.False(GitIgnoreCache.IsCached(d.InRoot(".gitignore")));
        }
        finally { File.SetUnixFileMode(d.InRoot(".gitignore"), UnixFileMode.UserRead | UnixFileMode.UserWrite); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Directory_only_rules_a_trailing_line_feed_and_every_rule_shape_decide_the_same_with_and_without_fast_paths(bool fast)
    {
        var ig = GitIgnore.Parse(["build/", "*.tmp", "cache*", "/top.txt", "docs/*.md", "a?c", "!important.tmp"], fast);
        Assert.True(ig.Match("build", true));
        Assert.Null(ig.Match("build", false));                                       // a file called build is not ignored by "build/"
        Assert.True(ig.Match("src/build", true));
        Assert.True(ig.Match("x.tmp", false));
        Assert.True(ig.Match("deep/er/x.tmp", false));
        Assert.False(ig.Match("deep/important.tmp", false));
        Assert.True(ig.Match("cache", false));
        Assert.True(ig.Match("src/cache-01", true));
        Assert.Null(ig.Match("src/mycache", false));
        Assert.True(ig.Match("top.txt", false));
        Assert.Null(ig.Match("sub/top.txt", false));                                 // anchored to the directory of the ignore file
        Assert.True(ig.Match("docs/a.md", false));
        Assert.Null(ig.Match("docs/sub/a.md", false));
        Assert.True(ig.Match("abc", false));
        Assert.Null(ig.Match("abbc", false));
        Assert.True(ig.Match("x.tmp\n", false));                                     // one trailing line feed is ignored, as by the regex
        Assert.True(ig.Match("top.txt\n", false));
        Assert.Null(ig.Match("", false));
    }
}

public class UnifiedDiffEdgeTests
{
    [Fact]
    public void A_change_too_large_for_the_line_matcher_is_reported_as_one_block_removed_and_one_added_and_still_applies()
    {
        // 2100 x 2100 differing lines exceed the comparison budget; the common head and tail are still recognised.
        var oldLines = new[] { "head" }.Concat(Enumerable.Range(0, 2100).Select(i => $"old {i}")).Append("tail").ToArray();
        var newLines = new[] { "head" }.Concat(Enumerable.Range(0, 2100).Select(i => $"new {i}")).Append("tail").ToArray();
        var (diff, added, removed) = UnifiedDiff.Create("big.txt", string.Join('\n', oldLines) + "\n", string.Join('\n', newLines) + "\n");

        Assert.Equal((2100, 2100), (added, removed));
        var lines = diff.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["--- a/big.txt", "+++ b/big.txt", "@@ -1,2102 +1,2102 @@", " head"], lines[..4]);
        Assert.Equal(Enumerable.Range(0, 2100).Select(i => $"-old {i}"), lines[4..2104]);
        Assert.Equal(Enumerable.Range(0, 2100).Select(i => $"+new {i}"), lines[2104..4204]);
        Assert.Equal([" tail"], lines[4204..]);
    }

    [Fact]
    public void Deleting_everything_and_adding_to_an_empty_file_use_the_zero_line_convention()
    {
        var (del, delAdded, delRemoved) = UnifiedDiff.Create("a.txt", "one\ntwo\n", "");
        Assert.Equal("--- a/a.txt\n+++ b/a.txt\n@@ -1,2 +0,0 @@\n-one\n-two\n", del);
        Assert.Equal((0, 2), (delAdded, delRemoved));

        var (add, addAdded, addRemoved) = UnifiedDiff.Create("a.txt", "", "one\n");
        Assert.Equal("--- a/a.txt\n+++ b/a.txt\n@@ -0,0 +1 @@\n+one\n", add);
        Assert.Equal((1, 0), (addAdded, addRemoved));
    }
}

public class KnowledgeBaseEdgeTests : IDisposable
{
    private readonly TestDir _dir = new();
    public void Dispose() => _dir.Dispose();
    private KnowledgeBaseService Kb() => new(_dir.Root);

    [Fact]
    public async Task Blank_path_is_not_configured_and_a_file_is_not_a_knowledge_base()
    {
        Assert.Equal("kb.not_configured", (await new KnowledgeBaseService("   ").ListAsync(null, default)).Error!.Code);
        _dir.Write("file.md", "x");
        var onFile = new KnowledgeBaseService(_dir.InRoot("file.md"));
        Assert.Equal("kb.not_found", (await onFile.ListAsync(null, default)).Error!.Code);
        Assert.Equal("kb.not_found", (await onFile.ReadAsync("file.md", null, null, default)).Error!.Code);
    }

    [Fact]
    public async Task Home_relative_path_is_expanded_only_for_a_leading_tilde_segment()
    {
        var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) return;
        var missing = "ass-kb-missing-" + Guid.NewGuid().ToString("N");

        var expanded = await new KnowledgeBaseService($" ~/{missing} ").ListAsync(null, default);
        Assert.Equal("kb.not_found", expanded.Error!.Code);
        Assert.Contains($"'{Path.Combine(home, missing)}'", expanded.Error.Message);

        // "~name" is not the home directory: left as written
        var literal = await new KnowledgeBaseService($"~{missing}").ListAsync(null, default);
        Assert.Contains($"'~{missing}'", literal.Error!.Message);

        if (Directory.Exists(home)) Assert.True((await new KnowledgeBaseService("~").ReadAsync("ass-no-such-file-" + missing, null, null, default)).Error!.Code is "file.not_found");
    }

    [Fact]
    public async Task Search_rejects_wordless_queries_escaping_and_invalid_globs_and_clamps_the_result_count()
    {
        _dir.Write("a.md", "alpha\n");
        _dir.Write("b.md", "alpha\n");
        var kb = Kb();
        Assert.Equal("kb.invalid_query", (await kb.SearchAsync(" ,; \"\t", null, 10, default)).Error!.Code);
        Assert.Equal("path.outside_root", (await kb.SearchAsync("alpha", "../*.md", 10, default)).Error!.Code);
        Assert.Equal("glob.invalid", (await kb.SearchAsync("alpha", "[z-a].md", 10, default)).Error!.Code);

        var one = (await kb.SearchAsync("alpha", null, 0, default)).Value;
        Assert.Equal((1, 2, 2), (one.Hits.Count, one.TotalMatchingFiles, one.FilesScanned));
        // repeated words count once; a glob limits which files are scanned at all
        var filtered = (await kb.SearchAsync("alpha ALPHA alpha", "./a.*", 10, default)).Value;
        Assert.Equal(["a.md"], filtered.Hits.Select(h => h.Path));
        Assert.Equal(1, filtered.FilesScanned);
        Assert.Equal(1, filtered.Hits[0].MatchedTerms);
    }

    [Fact]
    public async Task List_of_the_whole_base_is_sorted_skips_hidden_entries_and_rejects_paths_outside()
    {
        _dir.Write("b/two.md", "22");
        _dir.Write("a/one.md", "1");
        _dir.Write("top.md", "333");
        _dir.Write(".obsidian/config.json", "{}");
        _dir.Write("a/.hidden.md", "x");
        var kb = Kb();
        foreach (var path in new[] { null, "", ".", "  " })
            Assert.Equal([("top.md", 3L), ("a/one.md", 1L), ("b/two.md", 2L)], (await kb.ListAsync(path, default)).Value.Select(e => (e.Path, e.Bytes)));
        Assert.Equal("path.outside_root", (await kb.ListAsync("../outside", default)).Error!.Code);
        Assert.Equal("kb.not_found", (await kb.ListAsync("nope", default)).Error!.Code);
    }

    [Fact]
    public async Task Long_lines_are_clipped_and_occurrences_saturate_the_score()
    {
        _dir.Write("long.md", "needle " + new string('x', 400) + "\n");
        _dir.Write("many.md", string.Concat(Enumerable.Repeat("needle ", 80)) + "\n");
        var hits = (await Kb().SearchAsync("needle", null, 10, default)).Value.Hits;
        Assert.Equal(["many.md", "long.md"], hits.Select(h => h.Path));
        Assert.Equal(100 + 50, hits[0].Score);                                       // 80 occurrences count as 50
        Assert.Equal(100 + 1, hits[1].Score);
        Assert.EndsWith("...", hits[1].Lines.Single().Text);
        Assert.True(hits[1].Lines.Single().Text.Length < 400);
    }
}
