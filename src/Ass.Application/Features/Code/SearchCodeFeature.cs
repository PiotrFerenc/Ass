using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Code;

/// <summary>Read-only: ranked concept search over C# declarations (free words, identifiers, synonyms).</summary>
public sealed record SearchCodeQuery(string Query, string? Path = null, string? Kind = null, int MaxResults = SearchCodeQuery.DefaultMaxResults)
    : IRequest<Result<CodeSearchResult>>, IValidatableRequest
{
    public const int DefaultMaxResults = 15, HardMaxResults = 50, MaxQueryLength = 500;

    public Error? Validate() => Guard.First(Guard.NotBlank(Query, "query"), Guard.NoNul(Query, "query"), Guard.NoNul(Path, "path"),
        Query.Length > MaxQueryLength ? Error.Of(Guard.InvalidCode, $"'query' must not be longer than {MaxQueryLength} characters.") : null,
        Query.Any(char.IsLetterOrDigit) ? null : Error.Of(Guard.InvalidCode, "'query' needs at least one word or identifier; use grep for punctuation."),
        Kind is null || CodeSearchKinds.All.Contains(Kind, StringComparer.OrdinalIgnoreCase) ? null
            : Error.Of(Guard.InvalidCode, $"'kind' must be one of: {string.Join(", ", CodeSearchKinds.All)}."),
        MaxResults is < 1 or > HardMaxResults ? Error.Of(Guard.InvalidCode, $"'max_results' must be between 1 and {HardMaxResults}.") : null);
}

internal sealed class SearchCodeHandler(ICodeSearch search) : IRequestHandler<SearchCodeQuery, Result<CodeSearchResult>>
{
    public async ValueTask<Result<CodeSearchResult>> Handle(SearchCodeQuery r, CancellationToken ct) =>
        await search.SearchAsync(new CodeSearchRequest(r.Query, r.Path, r.Kind?.ToLowerInvariant(), r.MaxResults), ct);
}
