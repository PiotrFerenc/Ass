using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Lessons;

public sealed record SearchLessonsQuery(string Query, int MaxResults = 5) : IRequest<Result<IReadOnlyList<LessonMatch>>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(Query, nameof(Query)), Guard.NoNul(Query, nameof(Query)), Guard.Positive(MaxResults, nameof(MaxResults)));
}

internal sealed class SearchLessonsHandler(ILessonStore store) : IRequestHandler<SearchLessonsQuery, Result<IReadOnlyList<LessonMatch>>>
{
    public async ValueTask<Result<IReadOnlyList<LessonMatch>>> Handle(SearchLessonsQuery r, CancellationToken ct)
    {
        var hits = await store.SearchAsync(r.Query, Math.Min(r.MaxResults, 10), 1, ct).ConfigureAwait(false);
        await store.MarkUsedAsync(hits.Select(h => h.Lesson.Id), ct).ConfigureAwait(false);
        return Result<IReadOnlyList<LessonMatch>>.Ok(hits);
    }
}
