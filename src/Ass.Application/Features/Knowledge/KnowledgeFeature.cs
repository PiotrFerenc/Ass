using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Knowledge;

public sealed record SearchKnowledgeQuery(string Query, string? Glob = null, int MaxResults = 10) : IRequest<Result<KnowledgeSearchResult>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(Query, nameof(Query)), Guard.NoNul(Query, nameof(Query)), Guard.Positive(MaxResults, nameof(MaxResults)));
}

public sealed record ReadKnowledgeQuery(string Path, int? OffsetLine = null, int? MaxLines = null) : IRequest<Result<FileContent>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.Positive(OffsetLine, nameof(OffsetLine)), Guard.Positive(MaxLines, nameof(MaxLines)));
}

public sealed record ListKnowledgeQuery(string? Path = null) : IRequest<Result<IReadOnlyList<KnowledgeEntry>>>, IValidatableRequest
{
    public Error? Validate() => Guard.NoNul(Path, nameof(Path));
}

internal sealed class SearchKnowledgeHandler(IKnowledgeBase kb) : IRequestHandler<SearchKnowledgeQuery, Result<KnowledgeSearchResult>>
{
    public async ValueTask<Result<KnowledgeSearchResult>> Handle(SearchKnowledgeQuery r, CancellationToken ct) =>
        await kb.SearchAsync(r.Query, r.Glob, r.MaxResults, ct);
}

internal sealed class ReadKnowledgeHandler(IKnowledgeBase kb) : IRequestHandler<ReadKnowledgeQuery, Result<FileContent>>
{
    public async ValueTask<Result<FileContent>> Handle(ReadKnowledgeQuery r, CancellationToken ct) =>
        await kb.ReadAsync(r.Path, r.OffsetLine, r.MaxLines, ct);
}

internal sealed class ListKnowledgeHandler(IKnowledgeBase kb) : IRequestHandler<ListKnowledgeQuery, Result<IReadOnlyList<KnowledgeEntry>>>
{
    public async ValueTask<Result<IReadOnlyList<KnowledgeEntry>>> Handle(ListKnowledgeQuery r, CancellationToken ct) =>
        await kb.ListAsync(r.Path, ct);
}
