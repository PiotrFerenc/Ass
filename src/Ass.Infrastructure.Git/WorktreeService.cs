using System.Security.Cryptography;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Git;

/// <summary>
/// Git worktrees under .ass/state/worktrees (never committed, skipped by every search). Each starts from a snapshot of the working tree, not
/// from HEAD, so a sub-agent sees what the user sees. A collected change is a pair of trees in the object database: the worktree is gone by
/// the time the change is applied. Merging happens in a temporary index, so a conflict leaves the workspace as it was.
/// </summary>
internal sealed class WorktreeService(GitCli git, GitGate gate, GitOptions options) : IWorktreeService
{
    internal const string Directory_ = ".ass/state/worktrees";
    /// <summary>Changes kept; the oldest are forgotten first.</summary>
    internal const int Capacity = 32;
    /// <summary>A copy older than this was left behind by a process that ended abruptly.</summary>
    private static readonly TimeSpan Abandoned = TimeSpan.FromDays(1);
    // Hooks of the user (post-checkout) are not meant for our copies.
    private static readonly string[] NoHooks = ["-c", "core.hooksPath=/dev/null"];

    private sealed record Change(string Id, string BaseTree, string Tree);

    private readonly WorkingTree _files = new(git);
    private readonly List<Change> _changes = [];

    public async Task<Result<Worktree>> CreateAsync(CancellationToken ct)
    {
        using var _ = await gate.EnterAsync(ct);
        var snapshot = await _files.SnapshotAsync(ct);
        if (snapshot.IsFailure) return Result<Worktree>.Fail(snapshot.Error!);
        var parent = Path.Combine(git.WorkingDirectory, Directory_.Replace('/', Path.DirectorySeparatorChar));
        var id = "edit-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var path = Path.Combine(parent, id);
        try
        {
            for (var d = new DirectoryInfo(parent); d.FullName.Length > git.WorkingDirectory.Length; d = d.Parent!)
                if (d.LinkTarget is not null) return Result<Worktree>.Fail("worktree.unsafe_directory", $"'{d.FullName}' is a symbolic link; worktrees must stay inside the workspace.");
            Directory.CreateDirectory(parent);
            foreach (var old in new DirectoryInfo(parent).EnumerateDirectories("edit-*"))
                if (DateTime.UtcNow - old.CreationTimeUtc > Abandoned) await DeleteAsync(old.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Result<Worktree>.Fail("worktree.create_failed", ex.Message); }

        var prefix = await git.RunAsync(ct, "rev-parse", "--show-prefix");
        if (!prefix.Ok) return Result<Worktree>.Fail("worktree.create_failed", prefix.Error);
        var commit = await git.RunAsync([.. GitCli.AssIdentity, "commit-tree", snapshot.Value, "-m", id], ct);
        if (!commit.Ok) return Result<Worktree>.Fail("worktree.create_failed", commit.Error);
        try
        {
            var add = await git.RunAsync([.. NoHooks, "worktree", "add", "--detach", "--quiet", path, commit.Stdout.Trim()], ct);
            ct.ThrowIfCancellationRequested();
            if (!add.Ok) { await DeleteAsync(path); return Result<Worktree>.Fail("worktree.create_failed", add.Error); }
        }
        catch (OperationCanceledException) { await DeleteAsync(path); throw; }
        var root = Path.GetFullPath(Path.Combine(path, prefix.Stdout.Trim().Replace('/', Path.DirectorySeparatorChar))).TrimEnd(Path.DirectorySeparatorChar);
        Directory.CreateDirectory(root);   // a workspace directory without any file is not in the tree
        return new Worktree(id, path, root, snapshot.Value);
    }

    public async Task<Result<WorktreeChange>> CollectAsync(Worktree worktree, CancellationToken ct)
    {
        using var _ = await gate.EnterAsync(ct);
        var copy = At(worktree.RootPath);
        var snapshot = await new WorkingTree(copy).SnapshotAsync(ct);
        if (snapshot.IsFailure) return Result<WorktreeChange>.Fail(snapshot.Error!);
        var tree = await WithoutBuildOutputAsync(copy, worktree.BaseTree, snapshot.Value, ct);
        if (tree.IsFailure) return Result<WorktreeChange>.Fail(tree.Error!);
        var files = await FilesAsync(copy, worktree.BaseTree, tree.Value, ct);
        if (files.IsFailure) return Result<WorktreeChange>.Fail(files.Error!);
        if (files.Value.Count > 0)
        {
            _changes.RemoveAll(c => c.Id == worktree.Id);
            _changes.Add(new Change(worktree.Id, worktree.BaseTree, tree.Value));
            if (_changes.Count > Capacity) _changes.RemoveAt(0);
        }
        return new WorktreeChange(worktree.Id, files.Value);
    }

    public async Task RemoveAsync(Worktree worktree)
    {
        using var _ = await gate.EnterAsync(CancellationToken.None);
        await DeleteAsync(worktree.Path);
    }

    public async Task<Result<string>> PreviewAsync(IReadOnlyList<string> changeIds, CancellationToken ct)
    {
        using var _ = await gate.EnterAsync(ct);
        var merged = await MergeAsync(changeIds, ct);
        if (merged.IsFailure) return Result<string>.Fail(merged.Error!);
        var diff = await git.RunAsync(ct, "diff-tree", "-r", "-p", "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color", "--src-prefix=a/", "--dst-prefix=b/", "--relative", merged.Value.Current, merged.Value.Merged);
        return diff.Ok ? diff.Stdout : Result<string>.Fail("worktree.diff_failed", diff.Error);
    }

    public async Task<Result<AppliedRefactoring>> ApplyAsync(IReadOnlyList<string> changeIds, CancellationToken ct)
    {
        using var _ = await gate.EnterAsync(ct);
        var merged = await MergeAsync(changeIds, ct);
        if (merged.IsFailure) return Result<AppliedRefactoring>.Fail(merged.Error!);
        var (current, target) = merged.Value;
        var files = await FilesAsync(git, current, target, ct);
        if (files.IsFailure) return Result<AppliedRefactoring>.Fail(files.Error!);
        // Not cancelled half-way: some files of the change without the others would be worse than a late answer.
        var written = await _files.SwitchAsync(current, target, CancellationToken.None);
        if (written.IsFailure) return Result<AppliedRefactoring>.Fail(written.Error!);
        if (written.Value.Errors.Count > 0)
            return Result<AppliedRefactoring>.Fail("worktree.write_failed", $"some files could not be written, the others were: {string.Join("; ", written.Value.Errors)}");
        _changes.RemoveAll(c => changeIds.Contains(c.Id));
        return new AppliedRefactoring(string.Join(", ", changeIds), files.Value.Select(f => f.Path).ToList());
    }

    public void Clear()
    {
        // Not under the git gate: that one is awaited. A collection under way belongs to a turn, and turns end before a conversation does.
        _changes.Clear();
    }

    private GitCli At(string directory) => new(new GitOptions { WorkingDirectory = directory, CommandTimeout = options.CommandTimeout, MaxOutputChars = options.MaxOutputChars });

    /// <summary>The workspace now, and with the changes merged into it one after the other. Patches go through files, because git's text output is decoded and could not carry every encoding.</summary>
    private async Task<Result<(string Current, string Merged)>> MergeAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        static Result<(string, string)> Fail(string code, string message) => Result<(string, string)>.Fail(code, message);

        var changes = new List<Change>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            if (_changes.Find(c => c.Id == id) is not { } change)
                return Fail("worktree.unknown_change", $"there is no change '{id}'; it was already applied, or belongs to another conversation.");
            changes.Add(change);
        }
        var current = await _files.SnapshotAsync(ct);
        if (current.IsFailure) return Result<(string, string)>.Fail(current.Error!);
        var gitDir = await git.AbsoluteGitDirAsync(ct);
        var top = await git.RunAsync(ct, "rev-parse", "--show-toplevel");
        if (gitDir is null || !top.Ok) return Fail("worktree.merge_failed", top.Error);
        var repository = At(top.Stdout.Trim());   // "git apply" leaves out files outside its directory
        var index = Path.Combine(gitDir, $"ass-index-{Guid.NewGuid():N}");
        var patch = index + ".patch";
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
        try
        {
            var read = await repository.RunAsync(["read-tree", current.Value], ct, env);
            if (!read.Ok) return Fail("worktree.merge_failed", read.Error);
            foreach (var change in changes)
            {
                var diff = await repository.RunAsync(["diff-tree", "-r", "-p", "--binary", "--full-index", "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color",
                    "--src-prefix=a/", "--dst-prefix=b/", "--output=" + patch, change.BaseTree, change.Tree], ct);
                if (!diff.Ok) return Fail("worktree.merge_failed", diff.Error);
                var apply = await repository.RunAsync(["apply", "--cached", "--3way", "--whitespace=nowarn", patch], ct, env);
                if (apply.Ok) continue;
                ct.ThrowIfCancellationRequested();
                var unmerged = await repository.RunAsync(["diff", "--cached", "--name-only", "--diff-filter=U", "-z"], ct, env);
                var where = string.Join(", ", unmerged.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct());
                return Fail("worktree.conflict", $"change '{change.Id}' does not fit the workspace as it is now{(changes.Count > 1 ? " together with the other changes" : "")}: " +
                    $"{(where.Length > 0 ? "conflicts in " + where : apply.Error)}. Nothing was written.");
            }
            var tree = await repository.RunAsync(["write-tree"], ct, env);
            return tree.Ok ? (current.Value, tree.Stdout.Trim()) : Fail("worktree.merge_failed", tree.Error);
        }
        finally { WorkingTree.TryDelete(index); WorkingTree.TryDelete(patch); }
    }

    /// <summary>The sub-agent builds in its copy. In a repository that does not ignore bin/ and obj/ the results would become part of the change.</summary>
    private static async Task<Result<string>> WithoutBuildOutputAsync(GitCli copy, string baseTree, string tree, CancellationToken ct)
    {
        var added = await copy.RunAsync(ct, "diff-tree", "-r", "-z", "--name-only", "--no-renames", "--diff-filter=A", "--relative", baseTree, tree);
        if (!added.Ok) return Result<string>.Fail("worktree.diff_failed", added.Error);
        var output = added.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(p => p.Split('/')[..^1].Any(s => s is "bin" or "obj")).ToList();
        if (output.Count == 0) return tree;
        if (await copy.AbsoluteGitDirAsync(ct) is not { } gitDir) return Result<string>.Fail("worktree.diff_failed", "Not a git repository.");
        var index = Path.Combine(gitDir, $"ass-index-{Guid.NewGuid():N}");
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = index };
        try
        {
            foreach (var (args, input) in new (string[], string?)[] { (["read-tree", tree], null), (["update-index", "--force-remove", "-z", "--stdin"], string.Concat(output.Select(p => p + "\0"))) })
                if (await copy.RunAsync(args, ct, env, input) is { Ok: false } failed) return Result<string>.Fail("worktree.diff_failed", failed.Error);
            var clean = await copy.RunAsync(["write-tree"], ct, env);
            return clean.Ok ? clean.Stdout.Trim() : Result<string>.Fail("worktree.diff_failed", clean.Error);
        }
        finally { WorkingTree.TryDelete(index); }
    }

    private static async Task<Result<IReadOnlyList<WorktreeFile>>> FilesAsync(GitCli at, string from, string to, CancellationToken ct)
    {
        var status = await at.RunAsync(ct, "diff-tree", "-r", "-z", "--name-status", "--no-renames", "--relative", from, to);
        var lines = await at.RunAsync(ct, "diff-tree", "-r", "-z", "--numstat", "--no-renames", "--relative", from, to);
        if (!status.Ok || !lines.Ok) return Result<IReadOnlyList<WorktreeFile>>.Fail("worktree.diff_failed", (status.Ok ? lines : status).Error);
        var counts = lines.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t', 3)).Where(f => f.Length == 3)
            .ToDictionary(f => f[2], f => (Added: int.TryParse(f[0], out var a) ? a : 0, Removed: int.TryParse(f[1], out var r) ? r : 0), StringComparer.Ordinal);
        var tokens = status.Stdout.Split('\0');
        var files = new List<WorktreeFile>();
        for (var i = 0; i + 1 < tokens.Length; i += 2)
        {
            var n = counts.GetValueOrDefault(tokens[i + 1]);
            files.Add(new WorktreeFile(tokens[i + 1], tokens[i] is "A" or "D" ? tokens[i][0] : 'M', n.Added, n.Removed));
        }
        return files;
    }

    private async Task DeleteAsync(string path)
    {
        await git.RunAsync(CancellationToken.None, "worktree", "remove", "--force", "--force", path);
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* tried again when it counts as abandoned */ }
        await git.RunAsync(CancellationToken.None, "worktree", "prune");
    }
}
