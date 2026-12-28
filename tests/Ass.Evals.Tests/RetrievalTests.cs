using Ass.Evals;
using Xunit;

namespace Ass.Evals.Tests;

public class RetrievalTests
{
    [Fact]
    public void Questions_are_parsed_and_bad_lines_refused()
    {
        var q = Assert.Single(Retrieval.Parse("# note\n\nundo, restore => src/A.cs | src/B.cs\n"));
        Assert.Equal("undo, restore", q.Query);
        Assert.Equal(["src/A.cs", "src/B.cs"], q.Expected);
        Assert.Throws<EvalTaskException>(() => Retrieval.Parse("no arrow"));
        Assert.Throws<EvalTaskException>(() => Retrieval.Parse("# only a note"));
    }

    [Fact]
    public void Rank_counts_files_not_hits()
    {
        Assert.Equal(2, Retrieval.Rank(["a", "a", "b"], ["b", "c"]));
        Assert.Null(Retrieval.Rank(["a"], ["b"]));
    }

    [Fact]
    public async Task The_right_file_is_found_and_a_stale_question_is_an_error()
    {
        var dir = Directory.CreateTempSubdirectory("retrieval-test-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "Discounts.cs"), "class DiscountCalculator { decimal Rebate(decimal price) => price; }");
            await File.WriteAllTextAsync(Path.Combine(dir, "Other.cs"), "class Printer { void Print() { } }");
            var rows = await Retrieval.RunAsync(dir, Retrieval.Parse("compute discount => Discounts.cs"), default);
            Assert.Equal(1, Assert.Single(rows).Search);
            Assert.Contains("search_code: first 1", Retrieval.Render(rows, TimeSpan.Zero));
            await Assert.ThrowsAsync<EvalTaskException>(() => Retrieval.RunAsync(dir, Retrieval.Parse("x => Gone.cs"), default));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
