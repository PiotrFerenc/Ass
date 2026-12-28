namespace Ass.Infrastructure.Environment.Tests;

public class GitIgnoreTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static readonly string[] Patterns =
    [
        // plain names, anchored and not, directory-only, negated
        "foo", "/foo", "foo/", "/foo/", "!foo", "!foo/", "a/b", "/a/b", "a/b/", "!a/b", ".env", "Thumbs.db", "node_modules/", "a b", "foo.log",
        // one leading or trailing star
        "*.log", "!*.log", "*.log/", "*.user", "*~", "*.", "*.tar.gz", "Thumbs*", "_ReSharper*/", "!Thumbs*", "foo*", ".#*", "*foo",
        // must stay on the regex: anchored stars, several stars, classes, '?', escapes, '**'
        "/*.log", "a/*.log", "*.l*g", "*", "**", "f?o", "[Ff]oo", "*.[oa]", "foo\\*", "\\!foo", "\\#foo", "**/foo", "foo/**", "a/**/b", "*/foo", "foo/*",
        "f{o", "fo$", "fo+", "(foo)", "fo.o", "foo]", "^foo",
    ];

    private static readonly string[] Paths =
    [
        "foo", "a/foo", "a/b/foo", "foo/a", "foo.log", "a/foo.log", ".log", "a/.log", "x.log", "x.logx", "xlog", "log", "a.log/b", "afoo", "fooa", "a/fooa",
        "a/afoo", "a", "a/b", "a/b/c", "x/a/b", "b", "Thumbs.db", "a/Thumbs.db.bak", "xThumbs", "_ReSharper.x", ".env", "x.env", "a b", "x.user", "x~", "x.",
        "x.tar.gz", "foo*", "!foo", "#foo", "fao", "Foo", "x.o", "x.a", "f{o", "fo$", "fo+", "(foo)", "fo.o", "foXo", "foo]", "^foo", ".#x", "foo\n", "a/foo\n",
        "x.log\n", "foo\n\n", "fo\no", "a\n/foo", "fooa\n", "",
    ];

    public static IEnumerable<object[]> PatternData() => Patterns.Select(p => new object[] { p });

    [Theory]
    [MemberData(nameof(PatternData))]
    public void Fast_paths_decide_exactly_like_the_regex(string pattern)
    {
        var fast = GitIgnore.Parse([pattern]);
        var reference = GitIgnore.Parse([pattern], useFastPaths: false);
        foreach (var path in Paths)
            foreach (var isDir in new[] { false, true })
                Assert.True(reference.Match(path, isDir) == fast.Match(path, isDir), $"pattern '{pattern}', path '{path.Replace("\n", "\\n")}', directory {isDir}");
    }

    [Fact]
    public void Fast_paths_keep_rule_order_like_the_regex_for_whole_files()
    {
        // Every ordered pair of patterns: checks "last match wins" across fast and regex rules mixed in one file.
        foreach (var first in Patterns)
            foreach (var second in Patterns)
            {
                var fast = GitIgnore.Parse([first, second]);
                var reference = GitIgnore.Parse([first, second], useFastPaths: false);
                foreach (var path in Paths)
                    if (reference.Match(path, true) != fast.Match(path, true) || reference.Match(path, false) != fast.Match(path, false))
                        Assert.Fail($"patterns '{first}' then '{second}', path '{path.Replace("\n", "\\n")}'");
            }
    }

    [Fact]
    public void Semantics_anchoring_negation_directory_only_and_last_match_wins()
    {
        var gi = GitIgnore.Parse(["*.log", "!keep.log", "/top.txt", "build/", "docs/draft", "tmp*", "!tmp-keep", "keep.log.d/"]);
        Assert.True(gi.Match("x.log", false));
        Assert.True(gi.Match("deep/er/x.log", false));
        Assert.False(gi.Match("keep.log", false));              // negated later
        Assert.False(gi.Match("deep/keep.log", false));
        Assert.True(gi.Match("top.txt", false));                // anchored: root only
        Assert.Null(gi.Match("sub/top.txt", false));
        Assert.True(gi.Match("build", true));                   // directory-only
        Assert.True(gi.Match("sub/build", true));
        Assert.Null(gi.Match("build", false));
        Assert.True(gi.Match("docs/draft", false));             // a slash in the middle anchors
        Assert.Null(gi.Match("x/docs/draft", false));
        Assert.True(gi.Match("tmpfile", false));
        Assert.True(gi.Match("a/tmp", true));
        Assert.False(gi.Match("a/tmp-keep", false));
        Assert.Null(gi.Match("a/xtmp", false));

        // Order matters: the same rules the other way round give the opposite answer.
        Assert.True(GitIgnore.Parse(["!keep.log", "*.log"]).Match("keep.log", false));
        // Names are case-sensitive.
        Assert.Null(GitIgnore.Parse(["foo", "*.LOG", "Bar*"]).Match("Foo", false));
        Assert.Null(GitIgnore.Parse(["foo", "*.LOG", "Bar*"]).Match("x.log", false));
        Assert.Null(GitIgnore.Parse(["foo", "*.LOG", "Bar*"]).Match("barx", false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_last_matching_rule_decides_whatever_came_before_it(bool useFastPaths)
    {
        // The rules are searched from the end: the answer must be the one of the last rule that matches, not of the first, and a later
        // rule that does not apply (directory-only against a file, another name) must not hide an earlier one.
        var gi = GitIgnore.Parse(["*.log", "!keep.log", "keep.log", "!keep.log", "other", "keep.log/", "!nothing*"], useFastPaths);
        Assert.False(gi.Match("keep.log", false));              // ignore, keep, ignore, keep: the fourth rule wins for a file
        Assert.True(gi.Match("keep.log", true));                // ... and the directory-only sixth rule for a directory
        Assert.True(gi.Match("x.log", false));                  // only the first rule matches
        Assert.Null(gi.Match("x.txt", false));

        var flipped = GitIgnore.Parse(["!keep.log", "*.log", "!keep.log", "dir/**", "*.log"], useFastPaths);
        Assert.True(flipped.Match("keep.log", false));          // re-included twice, ignored again by the last rule
        Assert.True(flipped.Match("dir/keep.log", false));

        // A negation in the middle is overridden by a later regex rule and restored by a still later negation.
        var mixed = GitIgnore.Parse(["build*", "!build.props", "b[u]ild.*", "!*.props"], useFastPaths);
        Assert.False(mixed.Match("build.props", false));
        Assert.True(mixed.Match("build.targets", false));
        Assert.True(mixed.Match("buildx", false));
    }

    [Fact]
    public void Comments_blank_lines_escapes_and_trailing_spaces()
    {
        var gi = GitIgnore.Parse(["# comment", "", "  ", "foo   ", "\\#hash", "\\!bang", "bar\r"]);
        Assert.True(gi.Match("foo", false));
        Assert.True(gi.Match("#hash", false));
        Assert.True(gi.Match("!bang", false));
        Assert.True(gi.Match("bar", false));
        Assert.Null(gi.Match("# comment", false));
    }

    // ---- cache ---------------------------------------------------------------------------

    private static async Task<List<string>> Glob(TestDir d, string pattern = "**/*") =>
        (await d.Fs().GlobAsync(pattern, Ct)).Value.Select(m => m.Path).Where(p => !p.EndsWith(".gitignore", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task Edited_gitignore_is_seen_by_the_next_walk_even_right_after_the_previous_one()
    {
        using var d = new TestDir();
        d.Write("a.txt", ""); d.Write("b.txt", ""); d.Write("sub/a.txt", "");
        d.Write(".gitignore", "a.txt\n");
        Assert.Equal(["b.txt"], await Glob(d));
        // Same length, written immediately: the file's timestamp may not even have moved.
        d.Write(".gitignore", "b.txt\n");
        Assert.Equal(["a.txt", "sub/a.txt"], await Glob(d));
        File.Delete(d.InRoot(".gitignore"));
        Assert.Equal(["a.txt", "b.txt", "sub/a.txt"], await Glob(d));
        d.Write("sub/.gitignore", "a.txt\n");
        Assert.Equal(["a.txt", "b.txt"], await Glob(d));
    }

    [Fact]
    public async Task Cached_gitignore_is_dropped_when_the_file_changes_or_disappears()
    {
        using var d = new TestDir();
        var file = d.InRoot(".gitignore");
        d.Write("a.txt", ""); d.Write("b.txt", "");
        d.Write(".gitignore", "a.txt\n");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-2));

        Assert.Equal(["b.txt"], await Glob(d));
        Assert.True(GitIgnoreCache.IsCached(file));            // old enough to be trusted
        Assert.Equal(["b.txt"], await Glob(d));                // served from the cache

        // Same length, different (still old) timestamp.
        d.Write(".gitignore", "b.txt\n");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
        Assert.Equal(["a.txt"], await Glob(d));

        // Same timestamp, different length.
        var stamp = File.GetLastWriteTimeUtc(file);
        d.Write(".gitignore", "nothing\n");
        File.SetLastWriteTimeUtc(file, stamp);
        Assert.Equal(["a.txt", "b.txt"], await Glob(d));

        // A fresh edit is never cached.
        d.Write(".gitignore", "a.txt\n");
        Assert.Equal(["b.txt"], await Glob(d));
        Assert.False(GitIgnoreCache.IsCached(file));

        File.SetLastWriteTimeUtc(file, stamp);
        Assert.Equal(["b.txt"], await Glob(d));
        Assert.True(GitIgnoreCache.IsCached(file));
        File.Delete(file);
        Assert.Equal(["a.txt", "b.txt"], await Glob(d));
        Assert.False(GitIgnoreCache.IsCached(file));

        // Deleted, seen as deleted, then recreated with the same length and timestamp as the copy that had been cached.
        d.Write(".gitignore", "b.txt\n");
        File.SetLastWriteTimeUtc(file, stamp);
        Assert.Equal(["a.txt"], await Glob(d));
    }

    [Fact]
    public async Task New_files_and_git_info_exclude_are_seen_immediately()
    {
        using var d = new TestDir();
        d.Write("a.txt", "");
        Assert.Equal(["a.txt"], await Glob(d));
        d.Write("new/b.txt", "");
        Assert.Equal(["a.txt", "new/b.txt"], await Glob(d));
        d.Write(".git/info/exclude", "new/\n");
        Assert.Equal(["a.txt"], await Glob(d));
        d.Write(".git/info/exclude", "a.txt\n");
        Assert.Equal(["new/b.txt"], await Glob(d));
    }

    [Fact]
    public async Task Symlinked_gitignore_is_read_through_and_never_cached()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        var target = Path.Combine(d.Outside, "rules");
        File.WriteAllText(target, "a.txt\n");
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-2));
        File.CreateSymbolicLink(d.InRoot(".gitignore"), target);
        d.Write("a.txt", ""); d.Write("b.txt", "");
        Assert.Equal(["b.txt"], await Glob(d));
        Assert.False(GitIgnoreCache.IsCached(d.InRoot(".gitignore")));
        File.WriteAllText(target, "b.txt\n");
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-2));
        Assert.Equal(["a.txt"], await Glob(d));
    }

    // ---- walk limited to the literal directory prefix ---------------------------------------

    [Theory]
    [InlineData("src/app/**/*.cs", "src,app")]
    [InlineData("src/*.cs", "src")]
    [InlineData("src/a.cs", "src")]
    [InlineData("**/*.cs", "")]
    [InlineData("*.cs", "")]
    [InlineData("s*c/app/x", "")]
    [InlineData("src/a?p/x", "src")]
    [InlineData("src/[a]pp/x", "src")]
    [InlineData("src/a\\*/x", "src")]
    [InlineData("src//x", "src")]
    [InlineData("src/./x", "src")]
    [InlineData("a/b/c", "a,b")]
    public void Literal_directory_prefix(string glob, string expected) =>
        Assert.Equal(expected.Length == 0 ? [] : expected.Split(','), GlobPattern.LiteralDirectoryPrefix(glob));

    [Fact]
    public void Walk_from_a_prefix_equals_the_full_walk_filtered_to_that_subtree()
    {
        using var d = new TestDir();
        d.Write(".gitignore", "*.log\nhidden/\n/src/gen/\n!src/app/keep.log\n");
        d.Write("src/.gitignore", "local.txt\n/app/skipme/\n");
        d.Write("src/app/.gitignore", "!local.txt\n*.tmp\n");
        foreach (var f in new[]
                 {
                     "top.cs", "src/a.cs", "src/local.txt", "src/x.log", "src/app/b.cs", "src/app/local.txt", "src/app/keep.log", "src/app/x.tmp", "src/app/deep/c.cs",
                     "src/app/deep/local.txt", "src/app/skipme/d.cs", "src/gen/g.cs", "src/bin/o.cs", "src/app/obj/o.cs", "hidden/src/h.cs", "hidden/h.cs",
                     "srcx/e.cs", "other/src/app/f.cs", "bin/src/z.cs", "src/app.cs",
                 })
            d.Write(f, "");
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(Path.Combine(d.Outside, "app"));
            File.WriteAllText(Path.Combine(d.Outside, "app", "o.cs"), "");
            Directory.CreateSymbolicLink(d.InRoot("linked"), d.Outside);
        }

        var all = WorkspaceWalker.EnumerateFiles(d.Root, Ct).ToList();
        Assert.Contains("src/app/local.txt", all);
        Assert.DoesNotContain("src/local.txt", all);
        foreach (var prefix in new[] { "src", "src/app", "src/app/deep", "src/gen", "src/app/skipme", "hidden", "hidden/src", "bin/src", "src/bin", "linked", "linked/app", "missing", "top.cs", "src/a.cs", "other/src" })
        {
            var expected = all.Where(p => p.StartsWith(prefix + "/", StringComparison.Ordinal)).ToList();
            var actual = WorkspaceWalker.EnumerateFiles(d.Root, Ct, directoryPrefix: prefix.Split('/')).ToList();
            Assert.True(expected.SequenceEqual(actual), $"prefix '{prefix}': expected [{string.Join(", ", expected)}] but got [{string.Join(", ", actual)}]");
        }
    }

    [Fact]
    public async Task Glob_with_a_directory_prefix_still_honours_rules_above_it()
    {
        using var d = new TestDir();
        d.Write(".gitignore", "secret/\n*.gen.cs\n");
        d.Write("src/a.cs", ""); d.Write("src/a.gen.cs", ""); d.Write("src/sub/b.cs", ""); d.Write("secret/src/c.cs", ""); d.Write("bin/x/d.cs", ""); d.Write("src2/e.cs", "");
        Assert.Equal(["src/a.cs", "src/sub/b.cs"], await Glob(d, "src/**/*.cs"));
        Assert.Equal(["src/a.cs"], await Glob(d, "src/*.cs"));
        Assert.Equal(["src/sub/b.cs"], await Glob(d, "./src/sub/b.cs"));
        Assert.Empty(await Glob(d, "secret/**/*.cs"));
        Assert.Empty(await Glob(d, "bin/x/*.cs"));
        Assert.Empty(await Glob(d, "nowhere/**/*.cs"));
        var grep = await d.Fs().GrepAsync(new Ass.Application.Models.GrepOptions("^$", Glob: "src/**/*.cs"), Ct);
        Assert.Equal(["src/a.cs", "src/sub/b.cs"], grep.Value.Matches.Select(m => m.Path));
    }
}
