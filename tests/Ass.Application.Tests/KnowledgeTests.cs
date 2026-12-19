using Ass.Application.Abstractions;
using Ass.Application.Features.Knowledge;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

/// <summary>Port stub for containers that only need the handlers to resolve.</summary>
internal sealed class NoKnowledgeBase : IKnowledgeBase
{
    public Task<Result<KnowledgeSearchResult>> SearchAsync(string query, string? glob, int maxResults, CancellationToken ct) =>
        Task.FromResult(Result<KnowledgeSearchResult>.Ok(new KnowledgeSearchResult([new KnowledgeHit(query, 1, 1, [])], 1, 1)));
    public Task<Result<FileContent>> ReadAsync(string path, int? offsetLine, int? maxLines, CancellationToken ct) =>
        Task.FromResult(Result<FileContent>.Ok(new FileContent(path, "x", 1, false)));
    public Task<Result<IReadOnlyList<KnowledgeEntry>>> ListAsync(string? path, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<KnowledgeEntry>>.Ok([]));
}

/// <summary>Port stub for containers that only need the handlers to resolve.</summary>
internal sealed class NoOpenSpec : IOpenSpec
{
    public Task<Result<OpenSpecOverview>> ListAsync(CancellationToken ct) => Task.FromResult(Result<OpenSpecOverview>.Ok(new OpenSpecOverview([], [])));
    public Task<Result<IReadOnlyList<OpenSpecValidation>>> ValidateAsync(string? changeId, CancellationToken ct) =>
        Task.FromResult(Result<IReadOnlyList<OpenSpecValidation>>.Ok([]));
    public Task<Result<OpenSpecArchiveResult>> ArchiveAsync(string changeId, bool allowOpenTasks, CancellationToken ct) =>
        Task.FromResult(Result<OpenSpecArchiveResult>.Ok(new OpenSpecArchiveResult("a", [], 0, 0, 0, 0)));
}

public class KnowledgeTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Search_rejects_blank_query(string query)
    {
        var r = await new TestHost().Mediator.Send(new SearchKnowledgeQuery(query));
        Assert.True(r.IsFailure);
        Assert.Equal("validation.invalid", r.Error!.Code);
    }

    [Fact]
    public async Task Search_rejects_non_positive_limit_and_nul_path()
    {
        var m = new TestHost().Mediator;
        Assert.True((await m.Send(new SearchKnowledgeQuery("x", MaxResults: 0))).IsFailure);
        Assert.True((await m.Send(new ReadKnowledgeQuery("a\0b"))).IsFailure);
        Assert.True((await m.Send(new ReadKnowledgeQuery("a.md", OffsetLine: 0))).IsFailure);
        Assert.True((await m.Send(new ListKnowledgeQuery("a\0"))).IsFailure);
    }

    [Fact]
    public async Task Valid_requests_reach_the_port()
    {
        var m = new TestHost().Mediator;
        var s = await m.Send(new SearchKnowledgeQuery("deploy"));
        Assert.True(s.IsSuccess);
        Assert.Equal("deploy", s.Value.Hits.Single().Path);
        Assert.Equal("a.md", (await m.Send(new ReadKnowledgeQuery("a.md"))).Value.Path);
        Assert.True((await m.Send(new ListKnowledgeQuery())).IsSuccess);
    }
}
