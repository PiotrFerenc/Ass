using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Abstractions;

/// <summary>
/// Lessons learned from earlier work, one Markdown file per lesson under <c>.ass/lessons/</c> (inside the workspace, can be versioned).
/// Separate from the hand-written project memory: lessons are proposed by the agent, approved by the user, searched selectively and can be retired.
/// </summary>
public interface ILessonStore
{
    /// <summary>Workspace-relative directory of the lessons (".ass/lessons").</summary>
    string DirectoryPath { get; }

    Task<IReadOnlyList<Lesson>> ListAsync(bool includeRetired, CancellationToken ct);
    Task<Lesson?> GetAsync(string id, CancellationToken ct);

    /// <summary>Saves a new lesson, or merges it into an active lesson that says nearly the same (then Confirmations grows).</summary>
    Task<Result<LessonSaved>> SaveAsync(LessonDraft draft, CancellationToken ct);

    /// <summary>Ranked active lessons that match the words of the query (tags, title, situation, rule, paths); only those scoring at least minScore.</summary>
    Task<IReadOnlyList<LessonMatch>> SearchAsync(string query, int max, int minScore, CancellationToken ct);

    /// <summary>Counts a use (Hits, LastUsed) for the lessons that were handed to the agent.</summary>
    Task MarkUsedAsync(IEnumerable<string> ids, CancellationToken ct);

    /// <summary>Records how a recalled lesson turned out (Helped/Misled counters).</summary>
    Task<Result<Lesson>> RateAsync(string id, LessonVerdict verdict, CancellationToken ct);

    /// <summary>Retires a lesson: it stays on disk but is never recalled again.</summary>
    Task<Result> RetireAsync(string id, CancellationToken ct);
}
