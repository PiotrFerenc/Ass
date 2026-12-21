namespace Ass.Application.Models;

public sealed record GitStatus(string? Branch, IReadOnlyList<GitStatusEntry> Entries);
public sealed record GitStatusEntry(string Path, string Status);
public sealed record Checkpoint(string Id, string Label, DateTimeOffset CreatedAt);

/// <summary>Result of IGitService.InitAsync. BaselineCommit is null when the repository already had history.</summary>
public sealed record GitInitResult(bool AlreadyRepository, string? BaselineCommit, IReadOnlyList<string> ExcludedSecretFiles);

/// <summary>
/// Outcome of ICheckpointService.RestoreAsync. Convention: partial failures are a SUCCESS Result whose report has a
/// non-empty Errors list (one entry per file that could not be written/deleted); callers must check Errors.
/// </summary>
public sealed record RestoreReport(int Written, int Deleted, IReadOnlyList<string> Errors);

/// <summary>
/// One entry of <c>git worktree list</c>. <paramref name="Branch"/> is the short branch name, null for a detached HEAD or a bare repository.
/// <paramref name="ManagedName"/> is set when Ass manages the worktree (it lies directly in the worktrees directory): the name to pass
/// to the remove operation.
/// </summary>
public sealed record GitWorktree(string Path, string? Branch, string? Head, bool IsMain, bool IsLocked, bool IsPrunable, string? ManagedName)
{
    public bool IsManaged => ManagedName is not null;
}

/// <summary>The worktrees of the repository. <paramref name="ManagedDirectory"/> is where Ass creates its own (null when it cannot be determined).</summary>
public sealed record GitWorktreeList(IReadOnlyList<GitWorktree> Worktrees, string? ManagedDirectory);

/// <summary>
/// A created worktree. <paramref name="StartDirectory"/> is where the user should start Ass: the worktree itself, or the same
/// subdirectory as the current solution directory when that is not the top of the repository (a worktree always holds the whole repository).
/// </summary>
public sealed record GitWorktreeAdded(string Name, string Path, string Branch, bool BranchCreated, string? Base, string StartDirectory);

/// <summary>A removed worktree. The branch it had checked out (null when detached) is never deleted.</summary>
public sealed record GitWorktreeRemoved(string Name, string Path, string? Branch);
