using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;
using Microsoft.Extensions.Logging;

namespace Ass.Application.Features.Lessons;

public sealed record SearchLessonsQuery(string Query, int MaxResults = 5) : IRequest<Result<IReadOnlyList<LessonMatch>>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(Query, nameof(Query)), Guard.NoNul(Query, nameof(Query)), Guard.Positive(MaxResults, nameof(MaxResults)));
}

internal sealed class SearchLessonsHandler(ILessonStore store, ILogger<SearchLessonsHandler> logger) : IRequestHandler<SearchLessonsQuery, Result<IReadOnlyList<LessonMatch>>>
{
    public async ValueTask<Result<IReadOnlyList<LessonMatch>>> Handle(SearchLessonsQuery r, CancellationToken ct)
    {
        var hits = await store.SearchAsync(r.Query, Math.Min(r.MaxResults, 10), 1, ct).ConfigureAwait(false);
        if (hits.Count > 0) MarkUsedInBackground(hits.Select(h => h.Lesson.Id).ToList());
        return Result<IReadOnlyList<LessonMatch>>.Ok(hits);
    }

    /// <summary>The usage counters (Hits, LastUsed) are statistics: the search result does not wait for the store to rewrite the
    /// lesson files, and the write is not tied to the request's cancellation. Failures are logged, never lost silently.</summary>
    private void MarkUsedInBackground(IReadOnlyList<string> ids)
    {
        Task write;
        try { write = store.MarkUsedAsync(ids, CancellationToken.None); }
        catch (Exception ex) { LogFailure(ex, ids.Count); return; }
        if (write.IsCompletedSuccessfully) return;
        _ = write.ContinueWith(t => LogFailure(t.Exception!.GetBaseException(), ids.Count), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private void LogFailure(Exception ex, int count) => logger.LogWarning(ex, "Usage counters of {Count} lesson(s) were not updated", count);
}
