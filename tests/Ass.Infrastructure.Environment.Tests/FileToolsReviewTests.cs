using System.Diagnostics;
using Ass.Application.Models;

namespace Ass.Infrastructure.Environment.Tests;

/// <summary>Searches that used to find nothing, stop or hang without saying why.</summary>
public class FileToolsReviewTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static TestDir Sample()
    {
        var d = new TestDir();
        foreach (var f in new[] { "src/a.cs", "src/b.md", "src/deep/c.cs", "src/a..b.txt", "docs/d.md", "top.json" }) d.Write(f, "needle");
        return d;
    }

    [Theory]
    [InlineData("**/*.{cs,md}", "docs/d.md src/a.cs src/b.md src/deep/c.cs")]
    [InlineData("*.{cs,json}", "src/a.cs src/deep/c.cs top.json")]
    [InlineData("{src,docs}/*.md", "docs/d.md src/b.md")]
    [InlineData("src/{a.{cs,txt},b.md}", "src/a.cs src/b.md")]
    [InlineData("{src/deep,docs}", "docs/d.md src/deep/c.cs")]
    [InlineData("src", "src/a..b.txt src/a.cs src/b.md src/deep/c.cs")]
    [InlineData("./src/", "src/a..b.txt src/a.cs src/b.md src/deep/c.cs")]
    [InlineData("src/*/", "src/deep/c.cs")]
    [InlineData(".", "docs/d.md src/a..b.txt src/a.cs src/b.md src/deep/c.cs top.json")]
    [InlineData("a..b.txt", "src/a..b.txt")]
    [InlineData("<root>/src/*.cs", "src/a.cs")]
    [InlineData("<root>", "docs/d.md src/a..b.txt src/a.cs src/b.md src/deep/c.cs top.json")]
    [InlineData("<root>-other/*.cs", "")]
    [InlineData("top.json", "top.json")]
    public async Task Glob_and_grep_understand_the_usual_ways_to_name_files(string pattern, string expected)
    {
        using var d = Sample();
        pattern = pattern.Replace("<root>", d.Workspace().RootPath);
        Assert.Equal(expected, string.Join(' ', (await d.Fs().GlobAsync(pattern, Ct)).Value.Select(m => m.Path).Order(StringComparer.Ordinal)));
        Assert.Equal(expected, string.Join(' ', (await d.Fs().GrepAsync(new GrepOptions("needle", pattern), Ct)).Value.Matches.Select(m => m.Path).Order(StringComparer.Ordinal)));
    }

    [Theory]
    [InlineData("../*", "path.outside_root")]
    [InlineData("src/../../x", "path.outside_root")]
    [InlineData("{src,..}/*", "path.outside_root")]
    [InlineData("{1,2,3,4,5,6,7,8}{1,2,3,4,5,6,7,8}{1,2,3,4,5,6,7,8}", "glob.invalid")]
    public async Task Refused_globs(string pattern, string code)
    {
        using var d = Sample();
        Assert.Equal(code, (await d.Fs().GlobAsync(pattern, Ct)).Error?.Code);
        Assert.Equal(code, (await d.Fs().GrepAsync(new GrepOptions("x", pattern), Ct)).Error?.Code);
    }

    [Theory]
    [InlineData("a{b}c", "a{b}c")]
    [InlineData("a{b,c", "a{b,c")]
    [InlineData("{x{a,b}", "{xa {xb")]
    [InlineData("a{,b}", "a ab")]
    [InlineData("{a,b}{c,d}", "ac ad bc bd")]
    public void Brace_lists_expand_and_other_braces_stay(string glob, string expected) => Assert.Equal(expected.Split(' '), GlobPattern.ExpandBraces(glob));

    [Fact]
    public async Task Glob_returns_every_file()
    {
        using var d = new TestDir();
        for (var i = 0; i < 1100; i++) File.WriteAllText(d.InRoot($"f{i}.txt"), "");
        Assert.Equal(1100, (await d.Fs().GlobAsync("*.txt", Ct)).Value.Count);
    }

    [Fact]
    public async Task An_invalid_gitignore_rule_is_skipped_and_the_others_still_count()
    {
        using var d = new TestDir();
        d.Write("a.cs", "needle"); d.Write("b.log", "needle");
        d.Write(".gitignore", "[z-a]\n*.log\n");
        Assert.Equal(["a.cs"], (await d.Fs().GrepAsync(new GrepOptions("needle"), Ct)).Value.Matches.Select(m => m.Path));
        Assert.Equal([".gitignore", "a.cs"], (await d.Fs().GlobAsync("**", Ct)).Value.Select(m => m.Path));
    }

    [Fact]
    public async Task A_named_pipe_does_not_block_any_tool()
    {
        if (OperatingSystem.IsWindows()) return;
        using var d = new TestDir();
        d.Write("dir/a.txt", "needle");
        using (var p = Process.Start("mkfifo", d.InRoot("dir/pipe"))) { p.WaitForExit(); Assert.Equal(0, p.ExitCode); }
        var fs = d.Fs();
        var paths = new PathOperationsService(d.Workspace());

        // On a worker thread: a blocked open would otherwise also block the time limit.
        Task<T> Soon<T>(Func<Task<T>> call) => Task.Run(call).WaitAsync(Patience);
        Assert.Equal("file.not_regular", (await Soon(() => fs.ReadAsync("dir/pipe", null, null, Ct))).Error?.Code);
        Assert.Equal("file.not_regular", (await Soon(() => fs.WriteAsync("dir/pipe", "x", Ct))).Error?.Code);
        Assert.Equal("dir/a.txt", Assert.Single((await Soon(() => fs.GrepAsync(new GrepOptions("needle|^$"), Ct))).Value.Matches).Path);
        Assert.Equal("file.not_regular", (await Soon(() => paths.ApplyAsync(new PathOperation(PathOperationKind.Copy, "dir/pipe", "copy"), Ct))).Error?.Code);
        Assert.Equal("file.not_regular", (await Soon(() => paths.ApplyAsync(new PathOperation(PathOperationKind.Copy, "dir", "copy"), Ct))).Error?.Code);
        Assert.False(Directory.Exists(d.InRoot("copy")));
    }

    [Fact]
    public async Task Empty_files_are_still_read_searched_edited_and_copied()
    {
        using var d = new TestDir();
        d.Write("e.txt", "");
        Assert.Equal(new FileContent("e.txt", "", 0, false), (await d.Fs().ReadAsync("e.txt", null, null, Ct)).Value);
        Assert.Equal(1, Assert.Single((await d.Fs().GrepAsync(new GrepOptions("^$"), Ct)).Value.Matches).Line);
        Assert.True((await new PathOperationsService(d.Workspace()).ApplyAsync(new PathOperation(PathOperationKind.Copy, "e.txt", "f.txt"), Ct)).IsSuccess);
        Assert.True((await d.Fs().WriteAsync("e.txt", "x", Ct)).IsSuccess);
        Assert.Equal("x", File.ReadAllText(d.InRoot("e.txt")));
    }

    [Fact]
    public async Task A_file_without_read_permission_is_named_in_the_error()
    {
        if (OperatingSystem.IsWindows() || System.Environment.UserName == "root") return;
        using var d = new TestDir();
        d.Write("a.txt", "one");
        File.SetUnixFileMode(d.InRoot("a.txt"), UnixFileMode.None);
        Assert.Equal("file.read_failed: No permission to read 'a.txt'.", (await d.Fs().ReadAsync("a.txt", null, null, Ct)).Error?.ToString());
        Assert.Equal("file.read_failed", (await d.Fs().EditAsync("a.txt", "one", "two", false, Ct)).Error?.Code);
        Assert.Contains("[file.read_failed] No permission to read 'a.txt'", (await d.Fs().EditManyAsync([new("a.txt", "one", "two")], Ct)).Error?.Message);
    }
}
