namespace Ass.Infrastructure.Git.Tests;

public class DiffPathsTests
{
    [Fact]
    public async Task One_diff_covers_exactly_the_given_paths()
    {
        using var r = new TestRepo();
        r.Write("a.txt", "one\n");
        r.Write("dir/b.txt", "one\n");
        r.Write("c.txt", "one\n");
        await r.Git.InitAsync(default);
        r.Write("a.txt", "two-a\n");
        r.Write("dir/b.txt", "two-b\n");
        r.Write("c.txt", "two-c\n");

        var d = await r.Git.DiffPathsAsync(["dir/b.txt", "a.txt"], false, default);
        Assert.True(d.IsSuccess);
        Assert.Contains("+two-a", d.Value);
        Assert.Contains("+two-b", d.Value);
        Assert.DoesNotContain("two-c", d.Value);

        Assert.Equal("", (await r.Git.DiffPathsAsync(["a.txt", "c.txt"], true, default)).Value);
        r.Run("add", "c.txt");
        var staged = (await r.Git.DiffPathsAsync(["a.txt", "c.txt"], true, default)).Value;
        Assert.Contains("+two-c", staged);
        Assert.DoesNotContain("two-a", staged);
    }

    [Fact]
    public async Task Empty_list_gives_an_empty_diff_and_unsafe_paths_are_rejected()
    {
        using var r = new TestRepo();
        r.Write("a.txt", "one\n");
        await r.Git.InitAsync(default);
        r.Write("a.txt", "two\n");
        Assert.Equal("", (await r.Git.DiffPathsAsync([], false, default)).Value);   // never "diff of everything"
        Assert.Equal("path.outside_root", (await r.Git.DiffPathsAsync(["a.txt", "../x"], false, default)).Error!.Code);
        // option-looking path is treated as a path, not an option
        Assert.True((await r.Git.DiffPathsAsync(["a.txt", "--output=evil"], false, default)).IsSuccess);
        Assert.False(File.Exists(r.Path_("evil")));
    }
}
