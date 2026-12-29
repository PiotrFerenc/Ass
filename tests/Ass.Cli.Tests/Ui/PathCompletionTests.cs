using Ass.Cli.Ui;

namespace Ass.Cli.Tests.Ui;

public class PathCompletionTests
{
    private static async Task<PathCompletion> Of(params string[] files)
    {
        var c = new PathCompletion(_ => files);
        await c.Refresh();
        return c;
    }

    private static string[] Values(PathCompletion c, string partial) => c.Complete(partial)!.Select(i => i.Value).ToArray();

    [Fact]
    public async Task Best_matches_come_first_and_case_does_not_matter()
    {
        var c = await Of("docs/theme.md", "src/Ui/Theme.cs", "src/Ui/ThemeTests/a.txt", "src/MyTheme.cs", "x/subthemes/b.txt", "README.md");
        Assert.Equal(["@docs/theme.md ", "@src/Ui/Theme.cs ", "@src/Ui/ThemeTests/ ", "@src/Ui/ThemeTests/a.txt ", "@x/subthemes/ ", "@src/MyTheme.cs ", "@x/subthemes/b.txt "], Values(c, "theme"));
        Assert.Equal("@src/Ui/Theme.cs ", Values(c, "ui/th")[0]);
        Assert.Equal(["@README.md "], Values(c, "./readme"));
        Assert.Empty(Values(c, "nothing"));
    }

    [Fact]
    public async Task Nothing_typed_lists_the_top_of_the_tree_first()
    {
        var c = await Of("src/a/b.cs", "z.txt");
        Assert.Equal(["@src/ ", "@z.txt ", "@src/a/ ", "@src/a/b.cs "], Values(c, ""));
    }

    [Fact]
    public async Task Odd_names_are_quoted_or_left_out()
    {
        var c = await Of("my file.txt", "evil\u001b[2Jfile.txt");
        Assert.Equal(["@\"my file.txt\" "], Values(c, "file"));
    }

    [Fact]
    public async Task Asking_never_waits_for_the_walk_and_a_failing_walk_keeps_what_it_found()
    {
        using var release = new ManualResetEventSlim();
        IEnumerable<string> Walk() { yield return "a.txt"; release.Wait(); throw new IOException("gone"); }
        var c = new PathCompletion(_ => Walk());
        Assert.Null(c.Complete("a"));
        var walk = c.Refresh();
        release.Set();
        await walk;
        Assert.Equal(["@a.txt "], Values(c, "a"));
    }

    [Fact]
    public async Task The_number_of_files_and_candidates_is_limited()
    {
        var taken = 0;
        var c = new PathCompletion(_ => Enumerable.Range(0, int.MaxValue).Select(i => { taken++; return $"f{i}"; }));
        await c.Refresh();
        Assert.Equal(PathCompletion.MaxFiles, taken);
        Assert.Equal(PathCompletion.MaxCandidates, c.Complete("f")!.Count);
    }
}
