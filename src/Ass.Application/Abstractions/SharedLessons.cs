using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Abstractions;

/// <summary>
/// Lessons shared between repositories (directory in Ass:SharedLessonsPath). The agent only ever reads them; they are written solely by the user's
/// explicit /learn share. Counters (hits, helped, misled) of shared lessons are never changed: they stay local.
/// </summary>
public interface ISharedLessons
{
    bool IsConfigured { get; }

    /// <summary>The configured directory (for display), null when not configured.</summary>
    string? SharedDirectory { get; }

    Task<bool> ExistsAsync(string id, CancellationToken ct);

    /// <summary>Writes <c>&lt;id&gt;.md</c> with a "scope: shared" marker. Without <paramref name="overwrite"/> an existing file is never touched.</summary>
    Task<Result> PublishAsync(Lesson lesson, bool overwrite, CancellationToken ct);
}
