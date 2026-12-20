using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Lessons;

/// <summary>Active lessons that look stale: they misled the agent, point at paths that no longer exist, or were never useful.</summary>
public sealed record FindStaleLessonsQuery(DateTimeOffset Now) : IRequest<Result<IReadOnlyList<StaleLesson>>>;

internal sealed class FindStaleLessonsHandler(ILessonStore store, IFileSystem files) : IRequestHandler<FindStaleLessonsQuery, Result<IReadOnlyList<StaleLesson>>>
{
    internal const int NeverRecalledDays = 90, NotRecalledSinceDays = 180;

    public async ValueTask<Result<IReadOnlyList<StaleLesson>>> Handle(FindStaleLessonsQuery q, CancellationToken ct)
    {
        var stale = new List<StaleLesson>();
        var known = new Dictionary<string, bool>(StringComparer.Ordinal);   // pattern -> exists, for this request only
        foreach (var l in await store.ListAsync(includeRetired: false, ct).ConfigureAwait(false))
        {
            if (l.Shared) continue;   // shared lessons are read-only and judged by their owners, not by this repository
            var reasons = new List<string>();
            if (l.Misled >= 2 && l.Misled > l.Helped) reasons.Add($"it misled the agent {l.Misled}× (helped {l.Helped}×)");
            if (l.Paths.Count > 0 && !await AnyPathExistsAsync(l.Paths, known, ct).ConfigureAwait(false))
                reasons.Add("none of its paths exist any more: " + string.Join(", ", l.Paths));
            var idle = q.Now - (l.LastUsed ?? l.Created);
            if (l.Hits == 0 && q.Now - l.Created > TimeSpan.FromDays(NeverRecalledDays)) reasons.Add($"never recalled in {(int)(q.Now - l.Created).TotalDays} days");
            else if (l.Hits > 0 && idle > TimeSpan.FromDays(NotRecalledSinceDays)) reasons.Add($"not recalled for {(int)idle.TotalDays} days");
            if (reasons.Count > 0) stale.Add(new StaleLesson(l, reasons));
        }
        return Result<IReadOnlyList<StaleLesson>>.Ok(stale);
    }

    /// <summary>Literal paths are probed directly (no tree walk); only real wildcard patterns go through the glob, once per pattern and request.
    /// Not answered from one "**/*" listing: the glob stops at 1000 matches and would report false "stale" lessons.</summary>
    private async Task<bool> AnyPathExistsAsync(IReadOnlyList<string> patterns, Dictionary<string, bool> known, CancellationToken ct)
    {
        foreach (var p in patterns)
        {
            if (!known.TryGetValue(p, out var exists))
            {
                exists = p.IndexOfAny(['*', '?', '[']) >= 0 ? await GlobFindsAsync(p, ct).ConfigureAwait(false) : await LiteralExistsAsync(p, ct).ConfigureAwait(false);
                known[p] = exists;
            }
            if (exists) return true;
        }
        return false;
    }

    private async Task<bool> GlobFindsAsync(string pattern, CancellationToken ct)
    {
        var r = await files.GlobAsync(pattern, ct).ConfigureAwait(false);
        return r.IsFailure || r.Value.Count > 0;       // failure = cannot tell (invalid glob, unreadable tree): do not call it stale
    }

    private async Task<bool> LiteralExistsAsync(string path, CancellationToken ct)
    {
        var trimmed = path.TrimEnd('/');
        if (trimmed.Length == 0) return true;          // "/" = the workspace itself
        var r = await files.ExistsAsync(trimmed, ct).ConfigureAwait(false);
        return r.IsFailure || r.Value != PathKind.Missing;
    }
}
