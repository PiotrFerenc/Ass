using Ass.Application.Features.Git;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Git;

/// <summary>
/// Value of Ass:WorktreesDirectory, read once on first use (changing it needs a restart, like the other optional directories).
/// Absolute, or starting with '~'; anything else (blank, relative) means "not configured".
/// </summary>
internal sealed class WorktreeDirectorySetting(Func<string?> read)
{
    private readonly Lazy<string?> _value = new(() => Expand(read()));

    public string? Value => _value.Value;

    internal static string? Expand(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return null;
        var p = configured.Trim();
        if (p == "~" || p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith("~\\", StringComparison.Ordinal))
            p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), p.TrimStart('~').TrimStart('/', '\\'));
        return Path.IsPathRooted(p) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) : null;
    }
}

/// <summary>
/// Worktrees (FR-T3). The location is never an argument: Ass creates them directly in one directory OUTSIDE the repository
/// ("&lt;repository&gt;.worktrees" beside the main worktree, or Ass:WorktreesDirectory), because all file and shell access of the agent is
/// confined to the solution directory and a worktree inside it would show up as a second copy of the code to every search.
/// A worktree is "managed by Ass" when it lies directly in that directory; only those can be removed here.
/// </summary>
internal sealed partial class GitService
{
    private const string DirtyMarker = "contains modified or untracked files";

    /// <summary>What every worktree operation needs to know first. <paramref name="Directory"/> is physical (links resolved) or null with <paramref name="DirectoryProblem"/>.</summary>
    private sealed record WorktreeLayout(string TopLevel, string Prefix, List<WorktreeEntry> Entries, string? Directory, Error? DirectoryProblem);

    private async Task<Result<WorktreeLayout>> WorktreeLayoutAsync(CancellationToken ct)
    {
        // Outside a repository this fails with git's own message, like every other git operation here.
        var where = await git.RunAsync(ct, "rev-parse", "--show-toplevel", "--show-prefix");
        if (!where.Ok) return Result<WorktreeLayout>.Fail("git.worktree_failed", where.Error);
        var lines = where.Stdout.Split('\n');
        var top = lines[0].TrimEnd('\r');
        var prefix = lines.Length > 1 ? lines[1].TrimEnd('\r').TrimEnd('/') : "";

        var list = await git.RunAsync(["worktree", "list", "--porcelain"], ct, new Dictionary<string, string> { ["GIT_OPTIONAL_LOCKS"] = "0" });
        if (!list.Ok) return Result<WorktreeLayout>.Fail("git.worktree_failed", list.Error);
        var entries = WorktreeParser.Parse(list.Stdout);
        if (entries.Count == 0) return Result<WorktreeLayout>.Fail("git.worktree_failed", "git reported no worktrees.");

        var (directory, problem) = ManagedDirectory(top, entries[0]);
        return new WorktreeLayout(top, prefix, entries, directory, problem);
    }

    /// <summary>
    /// The directory Ass creates worktrees in. Named after the MAIN worktree, so a session started inside one of the managed worktrees
    /// uses the same directory. Refused when it lies inside the repository: that would put the copies back into the workspace.
    /// </summary>
    private (string? Directory, Error? Problem) ManagedDirectory(string topLevel, WorktreeEntry main)
    {
        var wanted = worktreeSetting?.Value;
        if (wanted is null)
        {
            var mainPath = Path.TrimEndingDirectorySeparator(main.Path);
            var parent = Path.GetDirectoryName(mainPath);
            var name = Path.GetFileName(mainPath);
            if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name))
                return (null, Error.Of("git.worktree_no_directory", "The repository has no parent directory to put worktrees in; set 'Ass:WorktreesDirectory'."));
            wanted = Path.Combine(parent, name + ".worktrees");
        }
        var physical = PhysicalPath.Resolve(wanted);
        if (physical is null) return (null, Error.Of("git.worktree_no_directory", $"Cannot resolve the worktrees directory '{wanted}'."));
        foreach (var repo in new[] { topLevel, main.Bare ? null : main.Path, git.WorkingDirectory })
            if (repo is not null && PhysicalPath.Resolve(repo) is { } real && PhysicalPath.IsInsideOrSame(physical, real))
                return (null, Error.Of("git.worktree_directory_inside_repository",
                    $"The worktrees directory '{physical}' is inside the repository; worktrees must live outside it. Change 'Ass:WorktreesDirectory'."));
        return (physical, null);
    }

    /// <summary>The name under which Ass manages a worktree, or null: directly in the managed directory, a plain name, and not the main worktree.</summary>
    private static string? ManagedName(WorktreeEntry entry, bool isMain, string? directory)
    {
        if (isMain || directory is null || PhysicalPath.Resolve(entry.Path) is not { } real) return null;
        var name = Path.GetFileName(real);
        return Path.GetDirectoryName(real) is { } parent && PhysicalPath.Same(parent, directory) && GitWorktreeRules.Name(name, "name") is null ? name : null;
    }

    public async Task<Result<GitWorktreeList>> ListWorktreesAsync(CancellationToken ct)
    {
        using var _ = await gate.EnterAsync(ct);
        var layout = await WorktreeLayoutAsync(ct);
        if (layout.IsFailure) return Result<GitWorktreeList>.Fail(layout.Error!);
        var l = layout.Value;
        var items = l.Entries.Select((e, i) => new GitWorktree(e.Path, e.Branch, e.Head, i == 0, e.Locked, e.Prunable, ManagedName(e, i == 0, l.Directory))).ToList();
        return new GitWorktreeList(items, l.Directory);
    }

    public async Task<Result<GitWorktreeAdded>> AddWorktreeAsync(string name, string? branch, string? baseRef, CancellationToken ct)
    {
        // The request validators already said no; repeated here because this is the last stop before a process is started.
        if (GitWorktreeRules.Name(name, "name") is { } badName) return Result<GitWorktreeAdded>.Fail(badName);
        if (GitWorktreeRules.Ref(branch, "branch") is { } badBranch) return Result<GitWorktreeAdded>.Fail(badBranch);
        if (GitWorktreeRules.Ref(baseRef, "base") is { } badBase) return Result<GitWorktreeAdded>.Fail(badBase);
        if (branch is not null && baseRef is not null)
            return Result<GitWorktreeAdded>.Fail("git.invalid_worktree", "'base' is the start point of a new branch; it cannot be combined with 'branch'.");

        using var _ = await gate.EnterAsync(ct);
        var layout = await WorktreeLayoutAsync(ct);
        if (layout.IsFailure) return Result<GitWorktreeAdded>.Fail(layout.Error!);
        var l = layout.Value;
        if (l.Directory is null) return Result<GitWorktreeAdded>.Fail(l.DirectoryProblem!);

        if (branch is not null)
        {
            // Only a local branch: without this check git would also accept a tag or commit (detached HEAD) or guess a remote branch.
            var exists = await git.RunAsync(ct, "rev-parse", "--verify", "--quiet", "refs/heads/" + branch);
            if (!exists.Ok) return Result<GitWorktreeAdded>.Fail("git.branch_not_found", $"There is no local branch '{branch}'. Omit 'branch' to create a new branch named '{name}'.");
        }
        else
        {
            var valid = await git.RunAsync(ct, "check-ref-format", "--branch", name);
            if (!valid.Ok) return Result<GitWorktreeAdded>.Fail("git.invalid_branch", $"'{name}' cannot be used as a branch name.");
            if (baseRef is not null)
            {
                var commit = await git.RunAsync(ct, "rev-parse", "--verify", "--quiet", "--end-of-options", baseRef + "^{commit}");
                if (!commit.Ok) return Result<GitWorktreeAdded>.Fail("git.base_not_found", $"'{baseRef}' does not name a commit.");
            }
        }

        var target = Path.Combine(l.Directory, name);
        if (PhysicalPath.Exists(target))
            return Result<GitWorktreeAdded>.Fail("git.worktree_exists", $"'{target}' already exists. Choose another name, or remove that worktree first.");
        var created = !Directory.Exists(l.Directory);
        try { Directory.CreateDirectory(l.Directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result<GitWorktreeAdded>.Fail("git.worktree_no_directory", $"Cannot create the worktrees directory '{l.Directory}': {ex.Message}");
        }
        // Resolved again now that the directory exists: the target must be exactly "<directory>/<name>" on disk, nothing a link could redirect.
        if (PhysicalPath.Resolve(target) is not { } physical || !PhysicalPath.Same(physical, Path.Combine(l.Directory, name))
            || PhysicalPath.Resolve(l.Directory) is not { } directoryNow || !PhysicalPath.Same(directoryNow, l.Directory))
            return Result<GitWorktreeAdded>.Fail("git.worktree_outside_directory", $"'{target}' does not resolve to a location directly inside the worktrees directory.");

        // "--" ends the options: the path and the branch or start point after it can only be read as positional arguments.
        string[] args = branch is not null
            ? ["worktree", "add", "--", physical, branch]
            : baseRef is not null ? ["worktree", "add", "-b", name, "--", physical, baseRef] : ["worktree", "add", "-b", name, "--", physical];
        var add = await git.RunAsync(args, ct);
        if (!add.Ok)
        {
            if (created) try { Directory.Delete(l.Directory); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not empty or gone */ }
            var hint = branch is null && add.Error.Contains("already exists", StringComparison.Ordinal) ? $" Pass branch='{name}' to check out the existing branch instead." : "";
            return Result<GitWorktreeAdded>.Fail("git.worktree_add_failed", add.Error + hint);
        }
        var start = l.Prefix.Length == 0 ? physical : Path.Combine(physical, l.Prefix.Replace('/', Path.DirectorySeparatorChar));
        return new GitWorktreeAdded(name, physical, branch ?? name, branch is null, branch is null ? baseRef ?? "HEAD" : null, start);
    }

    public async Task<Result<GitWorktreeRemoved>> RemoveWorktreeAsync(string name, bool discardChanges, CancellationToken ct)
    {
        if (GitWorktreeRules.Name(name, "name") is { } badName) return Result<GitWorktreeRemoved>.Fail(badName);

        using var _ = await gate.EnterAsync(ct);
        var layout = await WorktreeLayoutAsync(ct);
        if (layout.IsFailure) return Result<GitWorktreeRemoved>.Fail(layout.Error!);
        var l = layout.Value;
        if (l.Directory is null) return Result<GitWorktreeRemoved>.Fail(l.DirectoryProblem!);

        // Found through git's own list, never by building a path and trusting it: what is removed is a registered worktree of THIS
        // repository whose physical location is directly in the managed directory.
        var entry = l.Entries.Where((e, i) => string.Equals(ManagedName(e, i == 0, l.Directory), name, PhysicalPath.Comparison)).FirstOrDefault();
        if (entry is null)
            return Result<GitWorktreeRemoved>.Fail("git.worktree_not_managed",
                $"No worktree named '{name}' is managed by Ass (in '{l.Directory}'). Only worktrees created with git_worktree_add can be removed; git_worktree_list shows them.");
        var path = PhysicalPath.Resolve(entry.Path)!;
        if (PhysicalPath.Resolve(git.WorkingDirectory) is { } here && PhysicalPath.IsInsideOrSame(here, path))
            return Result<GitWorktreeRemoved>.Fail("git.worktree_in_use", $"This session runs inside the worktree '{name}'; remove it from a session started in another worktree.");

        string[] args = discardChanges ? ["worktree", "remove", "--force", "--", path] : ["worktree", "remove", "--", path];
        var remove = await git.RunAsync(args, ct);
        if (remove.Ok) return new GitWorktreeRemoved(name, path, entry.Branch);
        return remove.Error.Contains(DirtyMarker, StringComparison.Ordinal)
            ? Result<GitWorktreeRemoved>.Fail("git.worktree_dirty",
                $"The worktree '{name}' has uncommitted or untracked changes, so git refused to remove it and nothing was deleted. Commit or move them there first; " +
                "discard_changes=true removes it anyway and those changes are lost.")
            : Result<GitWorktreeRemoved>.Fail("git.worktree_remove_failed", remove.Error);
    }
}
