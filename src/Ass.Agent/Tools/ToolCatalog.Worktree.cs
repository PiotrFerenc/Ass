using System.ComponentModel;
using Ass.Application.Features.Git;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>
/// Git worktree group: git_worktree_list, git_worktree_add, git_worktree_remove. The model names a worktree; where it lives is decided
/// by the git infrastructure (always outside the workspace), so no tool here takes a path.
/// </summary>
internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> WorktreeTools() =>
    [
        Fn(ToolNames.GitWorktreeList, "Lists the git worktrees (path, branch, flags) and marks those managed by Ass.", GitWorktreeList),
        Fn(ToolNames.GitWorktreeAdd, "Creates a git worktree for parallel work on another branch, in a directory Ass chooses outside the workspace: the current working tree stays as it is, and its files cannot be read or edited from this session. Requires user approval.", GitWorktreeAdd),
        Fn(ToolNames.GitWorktreeRemove, "Removes a worktree created by git_worktree_add, keeping its branch. Requires user approval; fails if it has uncommitted changes unless discard_changes is true.", GitWorktreeRemove),
    ];

    private async Task<string> GitWorktreeList(CancellationToken ct = default) =>
        Render(await mediator.Send(new ListGitWorktreesQuery(), ct), ToolOutput.Worktrees);

    private async Task<string> GitWorktreeAdd([Description("Worktree name (letters, digits, . _ -); also the new branch name unless branch is given.")] string name,
        [Description("Existing local branch to check out instead of creating one.")] string? branch = null,
        [Description("Start point of the new branch (default HEAD).")] string? @base = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GitWorktreeAddCommand(name, Blank(branch), Blank(@base)), ct), ToolOutput.WorktreeAdded);

    private async Task<string> GitWorktreeRemove([Description("Worktree name, as shown by git_worktree_list.")] string name,
        [Description("Remove it even with uncommitted or untracked changes; they are lost.")] bool discard_changes = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new GitWorktreeRemoveCommand(name, discard_changes), ct), ToolOutput.WorktreeRemoved);
}
