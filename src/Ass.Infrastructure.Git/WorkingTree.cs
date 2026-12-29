using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Git;

/// <summary>
/// The files below a <see cref="GitCli"/>'s directory as git trees: takes a snapshot and turns one snapshot into another. Works on temporary
/// indexes only, so the user's branch, index and stash are never touched. Callers serialise access (see <see cref="GitGate"/>).
/// </summary>
internal sealed class WorkingTree(GitCli git)
{
    private const string GitlinkMode = "160000";

    /// <summary>Writes, replaces and deletes files so that the working tree goes from <paramref name="currentTree"/> (a fresh snapshot) to <paramref name="targetTree"/>.</summary>
    public async Task<Result<RestoreReport>> SwitchAsync(string currentTree, string targetTree, CancellationToken ct)
    {
        var diff = await git.RunAsync(ct, "diff-tree", "-r", "-z", "--no-renames", "--no-commit-id", "--relative", currentTree, targetTree);
        if (!diff.Ok) return Result<RestoreReport>.Fail("checkpoint.diff_failed", diff.Error);

        var deletes = new List<string>();
        var writes = new List<string>();
        var tok = diff.Stdout.Split('\0');
        for (var i = 0; i + 1 < tok.Length; i += 2)
        {
            var meta = tok[i].TrimStart(':').Split(' ');
            var path = tok[i + 1];
            if (meta.Length < 5 || path.Length == 0) continue;
            if (meta[0] == GitlinkMode || meta[1] == GitlinkMode) continue; // submodules/nested repos are not ours
            switch (meta[4][0])
            {
                case 'D': deletes.Add(path); break;
                case 'T': deletes.Add(path); writes.Add(path); break;
                default: writes.Add(path); break;
            }
        }
        if (deletes.Count == 0 && writes.Count == 0) return new RestoreReport(0, 0, []);

        var failures = new List<string>();
        var deleted = 0;
        var root = git.WorkingDirectory;
        foreach (var rel in deletes)
        {
            ct.ThrowIfCancellationRequested();
            var err = DeleteFile(root, rel);
            if (err is null) deleted++; else failures.Add($"delete {rel}: {err}");
        }

        var written = 0;
        if (writes.Count > 0)
        {
            var wr = await WriteFilesAsync(targetTree, writes, failures, ct);
            if (wr.IsFailure) return Result<RestoreReport>.Fail(wr.Error!);
            written = writes.Count - failures.Count(f => f.StartsWith("write ", StringComparison.Ordinal));
        }

        // Partial failure is a success Result with a non-empty Errors list (see RestoreReport).
        return new RestoreReport(written, deleted, failures);
    }

    private async Task<Result> WriteFilesAsync(string snapTree, List<string> paths, List<string> failures, CancellationToken ct)
    {
        var gitDir = await git.AbsoluteGitDirAsync(ct);
        if (gitDir is null) return Result.Fail("checkpoint.not_repository", "Not a git repository.");
        var tmp = Path.Combine(gitDir, $"ass-index-{Guid.NewGuid():N}");
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = tmp };
        try
        {
            var rt = await git.RunAsync(["read-tree", snapTree], ct, env);
            if (!rt.Ok) return Result.Fail("checkpoint.read_tree_failed", rt.Error);
            var batch = await git.RunAsync(["checkout-index", "-f", "-z", "--stdin"], ct, env, string.Concat(paths.Select(p => p + "\0")));
            if (batch.Ok) return Result.Ok();
            // Batch failed part-way: retry file by file to learn exactly which ones could not be written.
            foreach (var p in paths)
            {
                var one = await git.RunAsync(["checkout-index", "-f", "-z", "--stdin"], ct, env, p + "\0");
                if (!one.Ok) failures.Add($"write {p}: {one.Error}");
            }
            return Result.Ok();
        }
        finally { TryDelete(tmp); }
    }

    /// <summary>Deletes a file (never following symlinked parents) and prunes directories it leaves empty.</summary>
    private static string? DeleteFile(string root, string rel)
    {
        try
        {
            var parts = rel.Split('/');
            if (parts.Any(p => p is "" or "." or ".." or ".git")) return "unsafe path";
            var dir = root;
            foreach (var part in parts[..^1])
            {
                dir = Path.Combine(dir, part);
                if (!Directory.Exists(dir)) return null; // parent gone: nothing to delete
                if (new DirectoryInfo(dir).LinkTarget is not null) return "parent is a symlink";
            }
            var full = Path.Combine(dir, parts[^1]);
            if (Directory.Exists(full) && new DirectoryInfo(full).LinkTarget is null) return "is a directory";
            if (File.Exists(full) || new FileInfo(full).LinkTarget is not null)
            {
                try { File.SetAttributes(full, FileAttributes.Normal); } catch { /* best effort */ }
                File.Delete(full);
            }
            for (var d = new DirectoryInfo(dir); d.FullName.Length > root.Length && d.Exists; d = d.Parent!)
            {
                if (d.EnumerateFileSystemInfos().Any()) break;
                d.Delete();
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ex.Message; }
    }

    /// <summary>Tree of the current working tree (tracked + untracked, minus ignored) via a temporary index.</summary>
    public async Task<Result<string>> SnapshotAsync(CancellationToken ct)
    {
        await AssStateExclude.EnsureAsync(git, ct);
        var gitDir = await git.AbsoluteGitDirAsync(ct);
        if (gitDir is null) return Result<string>.Fail("checkpoint.not_repository", "Not a git repository.");
        var tmp = Path.Combine(gitDir, $"ass-index-{Guid.NewGuid():N}");
        try
        {
            var real = Path.Combine(gitDir, "index");
            if (File.Exists(real)) File.Copy(real, tmp); // keeps tracked-but-ignored files in the snapshot
            var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = tmp };
            var add = await git.RunAsync(["add", "-A", "--", "."], ct, env);
            if (!add.Ok) return Result<string>.Fail("checkpoint.add_failed", add.Error);
            var wt = await git.RunAsync(["write-tree"], ct, env);
            return wt.Ok ? wt.Stdout.Trim() : Result<string>.Fail("checkpoint.write_tree_failed", wt.Error);
        }
        catch (IOException ex) { return Result<string>.Fail("checkpoint.io_failed", ex.Message); }
        finally { TryDelete(tmp); }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* temp file */ }
    }
}
