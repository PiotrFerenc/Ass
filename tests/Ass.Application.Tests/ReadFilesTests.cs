using Ass.Application.Features.Files;
using Ass.Application.Models;

namespace Ass.Application.Tests;

public class ReadFilesTests
{
    [Fact]
    public async Task Every_entry_has_its_own_result_in_the_order_asked_for()
    {
        var h = new TestHost();
        var r = (await h.Mediator.Send(new ReadFilesQuery([new("a.cs"), null, new("b.cs", 0), new(" "), new("c.cs", 5, 2)]))).Value;
        Assert.Equal([null, "validation.invalid", "validation.invalid", "validation.invalid", null], r.Select(x => x.Error?.Code));
    }

    [Fact]
    public async Task The_list_must_have_one_to_twenty_entries()
    {
        var h = new TestHost();
        Assert.True((await h.Mediator.Send(new ReadFilesQuery([]))).IsFailure);
        Assert.True((await h.Mediator.Send(new ReadFilesQuery([.. Enumerable.Repeat(new FileRange("a.cs"), 21)]))).IsFailure);
        Assert.Equal(20, (await h.Mediator.Send(new ReadFilesQuery([.. Enumerable.Repeat(new FileRange("a.cs"), 20)]))).Value.Count);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public void Grep_accepts_up_to_ten_context_lines(int lines, bool valid) =>
        Assert.Equal(valid, new GrepFilesQuery(new GrepOptions("x", ContextLines: lines)).Validate() is null);
}
