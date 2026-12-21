using Ass.Application.Models;

namespace Ass.Agent.Tools;

internal static partial class ToolOutput
{
    /// <summary>Said after every worktree result that names a path: the model must not try to open it (the workspace confinement would refuse).</summary>
    private const string OutsideWorkspace = "It is outside this workspace: its files cannot be read or edited from this session.";

    public static string Worktrees(GitWorktreeList list)
    {
        var lines = list.Worktrees.Select(w =>
        {
            var head = w.Branch is not null ? $"branch {w.Branch}" : w.Head is { Length: > 0 } h ? $"detached HEAD {h[..Math.Min(7, h.Length)]}" : "no checkout";
            var flags = new List<string>();
            if (w.IsMain) flags.Add("main worktree");
            if (w.ManagedName is not null) flags.Add($"managed by Ass as '{w.ManagedName}'");
            if (w.IsLocked) flags.Add("locked");
            if (w.IsPrunable) flags.Add("prunable");
            return $"{w.Path} | {head}{(flags.Count == 0 ? "" : " | " + string.Join(", ", flags))}";
        }).ToList();
        lines.Add(list.ManagedDirectory is null
            ? "Ass has no directory for its own worktrees here."
            : $"Ass creates its worktrees in {list.ManagedDirectory} (git_worktree_add); only those can be removed with git_worktree_remove.");
        return Bound(string.Join('\n', lines));
    }

    public static string WorktreeAdded(GitWorktreeAdded w)
    {
        var what = w.BranchCreated ? $"on the new branch '{w.Branch}' (from {w.Base ?? "HEAD"})" : $"on the existing branch '{w.Branch}'";
        var sub = w.StartDirectory == w.Path ? "" : $"\nThe worktree holds the whole repository; this solution directory is {w.StartDirectory} there.";
        return $"Created worktree '{w.Name}' at {w.Path} {what}.{sub}\nThe user can work there by starting Ass in that directory: ass {w.StartDirectory}\n{OutsideWorkspace}";
    }

    public static string WorktreeRemoved(GitWorktreeRemoved w) =>
        $"Removed worktree '{w.Name}' ({w.Path})." + (w.Branch is null ? "" : $" The branch '{w.Branch}' was kept.");
}
