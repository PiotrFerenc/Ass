using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Abstractions;

/// <summary>
/// Separate copies of the workspace (git worktrees) in which edit sub-agents work, and the changes collected from them. A change reaches the
/// workspace only through <see cref="ApplyAsync"/>.
/// </summary>
public interface IWorktreeService
{
    /// <summary>A copy of the workspace as it is now, uncommitted and untracked files included, ignored files not. With <paramref name="continueChange"/> that
    /// change is merged into it; what is collected then contains the earlier work too and replaces it.</summary>
    Task<Result<Worktree>> CreateAsync(string? continueChange, CancellationToken ct);
    /// <summary>What was changed in the copy. The change is kept (without the copy, also when the program ends) until it is applied or two weeks old; one without files is not kept.</summary>
    Task<Result<WorktreeChange>> CollectAsync(Worktree worktree, CancellationToken ct);
    /// <summary>Deletes the copy. Best effort, never throws.</summary>
    Task RemoveAsync(Worktree worktree);
    /// <summary>The diff <see cref="ApplyAsync"/> would make in the workspace as it is now, or the conflict that prevents it.</summary>
    Task<Result<string>> PreviewAsync(IReadOnlyList<string> changeIds, CancellationToken ct);
    /// <summary>
    /// Merges the changes into the workspace (three-way, against the state each copy started from), all or none: nothing is written when one
    /// conflicts. The user's index and branch are not touched. Applied changes are forgotten.
    /// </summary>
    Task<Result<AppliedRefactoring>> ApplyAsync(IReadOnlyList<string> changeIds, CancellationToken ct);
}
