using Ass.Application.Abstractions;
using Ass.Application.Features.Code;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

internal sealed class RecordingCodeSearch : ICodeSearch
{
    public CodeSearchRequest? Last { get; private set; }
    public Task<Result<CodeSearchResult>> SearchAsync(CodeSearchRequest request, CancellationToken ct)
    {
        Last = request;
        return Task.FromResult(Result<CodeSearchResult>.Ok(new CodeSearchResult([], 0, 0, [], [], 0, 0)));
    }
}

public class SearchCodeTests
{
    [Fact]
    public async Task Kind_is_normalised_and_the_default_limit_applies()
    {
        var search = new RecordingCodeSearch();
        await new SearchCodeHandler(search).Handle(new SearchCodeQuery("retry", "src", "Method"), default);
        Assert.Equal(new CodeSearchRequest("retry", "src", "method", 15), search.Last);
    }

    [Theory]
    [InlineData("", null, 15)]
    [InlineData("!? ->", null, 15)]
    [InlineData("a\0b", null, 15)]
    [InlineData("retry", "namespace", 15)]
    [InlineData("retry", null, 0)]
    [InlineData("retry", null, 51)]
    public void Bad_arguments_are_rejected(string query, string? kind, int max) =>
        Assert.Equal("validation.invalid", new SearchCodeQuery(query, null, kind, max).Validate()?.Code);

    [Fact]
    public void Every_documented_kind_is_accepted_and_a_huge_query_is_not()
    {
        Assert.All(CodeSearchKinds.All, k => Assert.Null(new SearchCodeQuery("retry", Kind: k).Validate()));
        Assert.NotNull(new SearchCodeQuery(new string('x', 501)).Validate());
    }
}
