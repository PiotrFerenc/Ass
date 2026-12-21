namespace Ass.Agent.Tools;

/// <summary>Git worktree group: tool names. Part of <see cref="ToolNames"/>. Listing is read-only; adding and removing need approval.</summary>
public static partial class ToolNames
{
    public const string GitWorktreeList = "git_worktree_list", GitWorktreeAdd = "git_worktree_add", GitWorktreeRemove = "git_worktree_remove";

    public static IReadOnlyList<string> WorktreeAll => [GitWorktreeList, GitWorktreeAdd, GitWorktreeRemove];
    public static IReadOnlyList<string> WorktreeApproval => [GitWorktreeAdd, GitWorktreeRemove];
}
