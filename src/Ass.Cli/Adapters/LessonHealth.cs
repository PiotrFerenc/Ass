using Ass.Application.Features.Lessons;
using Ass.Application.Models;
using Mediator;

namespace Ass.Cli.Adapters;

/// <summary>Finds lessons that look stale (misleading, dead paths, never used), routed through Mediator (AR-1).</summary>
public interface ILessonHealth
{
    Task<IReadOnlyList<StaleLesson>> FindStaleAsync(CancellationToken ct);
}

public sealed class MediatorLessonHealth(IMediator mediator, TimeProvider? clock = null) : ILessonHealth
{
    public async Task<IReadOnlyList<StaleLesson>> FindStaleAsync(CancellationToken ct)
    {
        var r = await mediator.Send(new FindStaleLessonsQuery((clock ?? TimeProvider.System).GetUtcNow()), ct).ConfigureAwait(false);
        return r.IsSuccess ? r.Value : [];
    }
}
