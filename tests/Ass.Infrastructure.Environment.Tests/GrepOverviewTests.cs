using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

/// <summary>What grep reports beyond the plain list: totals, a spread sample, context and the limits of counting.</summary>
public class GrepOverviewTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static string Hits(int n) => string.Concat(Enumerable.Repeat("hit\n", n));

    private static async Task<GrepResult> Grep(FileSystemService fs, GrepOptions o) => (await fs.GrepAsync(o, Ct)).Value;

    [Fact]
    public async Task More_matches_than_asked_for_are_counted_and_the_sample_covers_every_project_and_file()
    {
        using var d = new TestDir();
        d.Write("a/A.csproj", ""); d.Write("a/one.cs", Hits(50)); d.Write("a/deep/two.cs", Hits(50));
        d.Write("src/b/B.csproj", ""); d.Write("src/b/x/y/three.cs", Hits(3));
        d.Write("docs/guide/four.md", Hits(1)); d.Write("root.txt", Hits(1));

        var r = await Grep(d.Fs(), new GrepOptions("hit", MaxResults: 9));
        Assert.Equal((105, null), (r.TotalMatches, r.StoppedAt));
        Assert.Equal([("root.txt", 1, "."), ("a/one.cs", 50, "a"), ("a/deep/two.cs", 50, "a"), ("docs/guide/four.md", 1, "docs"), ("src/b/x/y/three.cs", 3, "src/b")],
            r.Files.Select(f => (f.Path, f.Matches, f.Area)));
        Assert.Equal([("root.txt", 1), ("a/one.cs", 1), ("a/one.cs", 2), ("a/deep/two.cs", 1), ("a/deep/two.cs", 2), ("docs/guide/four.md", 1), ("src/b/x/y/three.cs", 1), ("src/b/x/y/three.cs", 2), ("src/b/x/y/three.cs", 3)],
            r.Matches.Select(m => (m.Path, m.Line)));

        // Exactly as many as asked for is a complete result, in plain order.
        Assert.Equal(105, (await Grep(d.Fs(), new GrepOptions("hit", MaxResults: 105))).Matches.Count);
    }

    [Fact]
    public async Task The_project_is_found_above_the_subtree_a_glob_limits_the_search_to_and_one_in_the_root_does_not_count()
    {
        using var d = new TestDir();
        d.Write("Root.csproj", ""); d.Write("src/b/B.csproj", ""); d.Write("src/b/x/f.cs", "hit"); d.Write("tools/t/g.cs", "hit");
        Assert.Equal("src/b", Assert.Single((await Grep(d.Fs(), new GrepOptions("hit", "src/b/x/*.cs"))).Files).Area);
        Assert.Equal("tools", Assert.Single((await Grep(d.Fs(), new GrepOptions("hit", "tools/**"))).Files).Area);
    }

    [Fact]
    public async Task Files_only_counts_without_returning_matches()
    {
        using var d = new TestDir();
        d.Write("a.cs", Hits(3)); d.Write("b.cs", Hits(2));
        var r = await Grep(d.Fs(), new GrepOptions("hit", MaxResults: 1, FilesOnly: true));
        Assert.Empty(r.Matches);
        Assert.Equal([("a.cs", 3), ("b.cs", 2)], r.Files.Select(f => (f.Path, f.Matches)));
    }

    [Fact]
    public async Task Counting_ends_at_the_limits_and_says_where()
    {
        using var d = new TestDir();
        d.Write("a.txt", Hits(FileSystemService.MaxCountedMatches)); d.Write("b.txt", Hits(5));
        var many = await Grep(d.Fs(), new GrepOptions("hit", MaxResults: 10));
        Assert.Equal((FileSystemService.MaxCountedMatches, "a.txt", 10), (many.TotalMatches, many.StoppedAt, many.Matches.Count));

        using var e = new TestDir();
        for (var i = 0; i < 9; i++) e.Write($"f{i}.txt", Hits(2));
        var files = await Grep(new FileSystemService(e.Workspace()) { MaxFilesAfterFull = 3 }, new GrepOptions("hit", MaxResults: 3));
        Assert.Equal(("f4.txt", 10), (files.StoppedAt, files.TotalMatches));   // full after f1, then f2, f3 and f4
    }

    [Fact]
    public async Task A_slow_pattern_fails_the_search_only_while_the_result_is_not_full()
    {
        using var d = new TestDir();
        d.Write("a.txt", "aab\naab\n"); d.Write("b.txt", new string('a', 60) + "!\n");
        const string slow = "^(a+)+b$";
        Assert.Equal("grep.timeout", (await d.Fs().GrepAsync(new GrepOptions(slow), Ct)).Error?.Code);
        var r = await Grep(d.Fs(), new GrepOptions(slow, MaxResults: 2));
        Assert.Equal((2, "b.txt"), (r.Matches.Count, r.StoppedAt));
    }

    [Fact]
    public async Task Context_has_the_lines_around_a_match_and_marks_neighbouring_matches()
    {
        using var d = new TestDir();
        d.Write("a.txt", "1\r\n2\r\nhit 3\r\n4\r\nhit 5\r\n");
        var r = await Grep(d.Fs(), new GrepOptions("hit", ContextLines: 2));
        string Show(GrepMatch m) => string.Join("|", m.Context!.Select(l => (l.IsMatch ? ">" : "") + l.Line + ":" + l.Text));
        Assert.Equal(["1:1|2:2|>3:hit 3|4:4|>5:hit 5", ">3:hit 3|4:4|>5:hit 5"], r.Matches.Select(Show));

        // A match on the empty line after the last line feed keeps that line.
        var empty = Assert.Single((await Grep(d.Fs(), new GrepOptions("^$", ContextLines: 1))).Matches);
        Assert.Equal("5:hit 5|>6:", Show(empty));
        Assert.All((await Grep(d.Fs(), new GrepOptions("hit"))).Matches, m => Assert.Null(m.Context));
    }

    [Fact]
    public async Task The_overview_does_not_depend_on_the_parallelism()
    {
        using var d = new TestDir();
        var rnd = new Random(3);
        for (var i = 0; i < 90; i++) d.Write($"p{i % 6}/s{i % 4}/f{i:00}.txt", string.Join('\n', Enumerable.Range(0, 30).Select(n => rnd.Next(3) == 0 ? "hit" : "miss")));
        for (var i = 0; i < 4; i++) d.Write($"p{i}/P.csproj", "");
        var fs = new FileSystemService(d.Workspace()) { MaxFilesAfterFull = 40 };
        static string Flat(GrepResult r) => string.Join('\n', r.Matches.Select(m => $"{m.Path}:{m.Line}:{string.Join('|', m.Context ?? [])}")) + "\n" + string.Join('\n', r.Files) + r.StoppedAt;
        var before = FileSystemService.GrepParallelism;
        try
        {
            foreach (var o in new[] { new GrepOptions("hit", MaxResults: 25), new GrepOptions("hit", MaxResults: 25, ContextLines: 2), new GrepOptions("hit", MaxResults: 25, FilesOnly: true), new GrepOptions("hit", MaxResults: 5000) })
            {
                FileSystemService.GrepParallelism = 1;
                var sequential = Flat(await Grep(fs, o));
                foreach (var dop in new[] { 2, 8 }) { FileSystemService.GrepParallelism = dop; Assert.Equal(sequential, Flat(await Grep(fs, o))); }
            }
        }
        finally { FileSystemService.GrepParallelism = before; }
    }
}
