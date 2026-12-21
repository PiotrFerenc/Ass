using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Git;

/// <summary>
/// Snapshots the working tree as commits on refs/ass/checkpoints/*, built with a temporary index so the user's
/// branch, index and stash are never touched.
/// <para>
/// A checkpoint whose tree equals the newest existing checkpoint is not stored again: <see cref="CreateAsync"/> then returns that
/// existing checkpoint. /undo restores the newest checkpoint, and restoring uses only its tree, so the result is the same as if a
/// duplicate had been written. Only the newest <see cref="GitOptions.CheckpointRetention"/> checkpoints are kept.
/// </para>
/// <para>
/// The index is deliberately rebuilt from a copy of the user's index every time rather than kept between checkpoints. A kept index
/// would save re-hashing files that are untracked for the user, but it drifts from what a fresh copy gives whenever the user's index
/// or the ignore rules change (a file that became ignored would stay in every later snapshot; a tracked-but-ignored file that was
/// deleted and recreated would be lost; skip-worktree and assume-unchanged flags would go stale), and a wrong snapshot means a wrong /undo.
/// </para>
/// </summary>
internal sealed partial class CheckpointService(GitCli git, GitGate gate, GitOptions options) : ICheckpointService
{
    private const string RefPrefix = "refs/ass/checkpoints/";
    private const string GitlinkMode = "160000";

    private sealed record Known(string Id, string Tree, string Label, DateTimeOffset CreatedAt);

    // Guarded by the git gate. Trusted only while the newest ref still carries this id (another process may have added one).
    private Known? _newest;
    private bool _headSeen;

    public async Task<Result<Checkpoint>> CreateAsync(string label, CancellationToken ct)
    {
        label = SanitizeLabel(label);
        using var _ = await gate.EnterAsync(ct);
        var tree = await SnapshotTreeAsync(ct);
        if (tree.IsFailure) return Result<Checkpoint>.Fail(tree.Error!);

        // Ref names only: no object is read, so this stays cheap however many checkpoints exist. Newest first (ids start with a UTC timestamp).
        var existing = new List<string>();
        var refs = await git.RunAsync(ct, "for-each-ref", "--sort=-refname", "--format=%(refname)", RefPrefix);
        if (refs.Ok)
            foreach (var line in refs.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var name = line.TrimEnd('\r');
                if (name.StartsWith(RefPrefix, StringComparison.Ordinal) && name.Length > RefPrefix.Length) existing.Add(name);
            }

        if (existing.Count > 0 && await NewestAsync(existing[0][RefPrefix.Length..], ct) is { } newest && newest.Tree == tree.Value)
            return new Checkpoint(newest.Id, newest.Label, newest.CreatedAt);

        var commit = await CommitTreeAsync(tree.Value, label, ct);
        if (!commit.Ok) return Result<Checkpoint>.Fail("checkpoint.commit_failed", commit.Error);
        var sha = commit.Stdout.Trim();

        var id = $"{DateTime.UtcNow:yyyyMMddTHHmmssfff}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
        var keep = options.CheckpointRetention;
        var stale = keep > 0 && existing.Count + 1 > keep ? existing.Skip(keep - 1).ToList() : [];
        var stored = false;
        if (stale.Count > 0)
        {
            // One transaction: the new ref appears and the oldest ones go. If it is refused (say a ref vanished meanwhile),
            // the plain create below still runs and pruning is retried with the next checkpoint.
            var script = new System.Text.StringBuilder().Append("create ").Append(RefPrefix).Append(id).Append(' ').Append(sha).Append('\n');
            foreach (var name in stale) script.Append("delete ").Append(name).Append('\n');
            stored = (await git.RunAsync(["update-ref", "--stdin"], ct, stdin: script.ToString())).Ok;
        }
        if (!stored)
        {
            var upd = await git.RunAsync(ct, "update-ref", RefPrefix + id, sha);
            if (!upd.Ok) return Result<Checkpoint>.Fail("checkpoint.ref_failed", upd.Error);
        }
        var created = new Checkpoint(id, label, DateTimeOffset.UtcNow);
        _newest = new Known(id, tree.Value, label, created.CreatedAt);
        return created;
    }

    /// <summary>Tree, label and time of the newest checkpoint: remembered from our own last create, otherwise read from the ref (one process).</summary>
    private async Task<Known?> NewestAsync(string id, CancellationToken ct)
    {
        if (_newest is { } known && known.Id == id) return known;
        if (!IdPattern().IsMatch(id)) return null;
        var r = await git.RunAsync(ct, "for-each-ref", "--format=%(refname)%09%(tree)%09%(creatordate:iso-strict)%09%(contents:subject)", RefPrefix + id);
        if (!r.Ok) return null;
        foreach (var line in r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.TrimEnd('\r').Split('\t', 4);
            if (f.Length < 4 || f[0] != RefPrefix + id || f[1].Length == 0) continue;
            var when = DateTimeOffset.TryParse(f[2], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : default;
            return _newest = new Known(id, f[1], f[3], when);
        }
        return null;
    }

    private async Task<GitOutput> CommitTreeAsync(string tree, string label, CancellationToken ct)
    {
        // HEAD rarely disappears once seen, so it is not re-checked per checkpoint; if it did (orphan branch), the retry sorts it out.
        var withParent = _headSeen || (_headSeen = await git.HasHeadAsync(ct));
        var commit = await git.RunAsync(CommitArgs(tree, label, withParent), ct);
        if (commit.Ok || !withParent) return commit;
        _headSeen = await git.HasHeadAsync(ct);
        return _headSeen ? commit : await git.RunAsync(CommitArgs(tree, label, false), ct);
    }

    private static List<string> CommitArgs(string tree, string label, bool withParent)
    {
        var args = new List<string>(GitCli.AssIdentity) { "commit-tree", tree };
        if (withParent) { args.Add("-p"); args.Add("HEAD"); }
        args.Add("-m"); args.Add(label);
        return args;
    }

    public async Task<Result<IReadOnlyList<Checkpoint>>> ListAsync(CancellationToken ct)
    {
        using var _ = await gate.EnterAsync(ct);
        var r = await git.RunAsync(ct, "for-each-ref", "--sort=-refname", "--format=%(refname)%09%(creatordate:iso-strict)%09%(contents:subject)", RefPrefix);
        if (!r.Ok) return Result<IReadOnlyList<Checkpoint>>.Fail("checkpoint.list_failed", r.Error);
        var list = new List<Checkpoint>();
        foreach (var line in r.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.TrimEnd('\r').Split('\t', 3);
            if (f.Length < 3 || !f[0].StartsWith(RefPrefix, StringComparison.Ordinal)) continue;
            var when = DateTimeOffset.TryParse(f[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : default;
            list.Add(new Checkpoint(f[0][RefPrefix.Length..], f[2], when));
        }
        return list;
    }

    public async Task<Result<RestoreReport>> RestoreAsync(string checkpointId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(checkpointId) || !IdPattern().IsMatch(checkpointId))
            return Result<RestoreReport>.Fail("checkpoint.invalid_id", "Invalid checkpoint id.");
        using var _ = await gate.EnterAsync(ct);

        var snap = await git.RunAsync(ct, "rev-parse", "--verify", "-q", RefPrefix + checkpointId + "^{tree}");
        if (!snap.Ok) return Result<RestoreReport>.Fail("checkpoint.not_found", $"Checkpoint not found: {checkpointId}");
        var snapTree = snap.Stdout.Trim();

        var current = await SnapshotTreeAsync(ct);
        if (current.IsFailure) return Result<RestoreReport>.Fail(current.Error!);

        var diff = await git.RunAsync(ct, "diff-tree", "-r", "-z", "--no-renames", "--no-commit-id", "--relative", current.Value, snapTree);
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
            var wr = await WriteFilesAsync(snapTree, writes, failures, ct);
            if (wr.IsFailure) return Result<RestoreReport>.Fail(wr.Error!);
            written = writes.Count - failures.Count(f => f.StartsWith("write ", StringComparison.Ordinal));
        }

        // Partial failure is a success Result with a non-empty Errors list (see RestoreReport).
        return new RestoreReport(written, deleted, failures);
    }

    public async Task<Result<string>> DiffWorkingTreeAsync(string baseRef, string? pathPattern, CancellationToken ct)
    {
        // Validated by the request already; repeated here because this is the last stop before a process is started.
        if (Ass.Application.Features.Git.GitWorktreeRules.Ref(baseRef, "base") is { } bad) return Result<string>.Fail(bad);
        if (string.IsNullOrWhiteSpace(baseRef)) return Result<string>.Fail("git.base_not_found", "No base to compare with.");
        using var _ = await gate.EnterAsync(ct);
        // "--end-of-options" keeps a name that starts with '-' from ever being read as an option; "^{tree}" makes it a tree or nothing.
        var tree = await git.RunAsync(ct, "rev-parse", "--verify", "--quiet", "--end-of-options", baseRef + "^{tree}");
        if (!tree.Ok || tree.Stdout.Trim().Length == 0)
            return Result<string>.Fail("git.base_not_found", $"'{baseRef}' does not name a commit in this repository.");
        return await DiffToWorkingTreeAsync(tree.Stdout.Trim(), pathPattern, ct);
    }

    public async Task<Result<string>> DiffSinceCheckpointAsync(string checkpointId, string? pathPattern, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(checkpointId) || !IdPattern().IsMatch(checkpointId))
            return Result<string>.Fail("checkpoint.invalid_id", "Invalid checkpoint id.");
        using var _ = await gate.EnterAsync(ct);
        var snap = await git.RunAsync(ct, "rev-parse", "--verify", "-q", RefPrefix + checkpointId + "^{tree}");
        if (!snap.Ok) return Result<string>.Fail("checkpoint.not_found", $"Checkpoint not found: {checkpointId}");
        return await DiffToWorkingTreeAsync(snap.Stdout.Trim(), pathPattern, ct);
    }

    /// <summary>
    /// Diff of two trees: the given one and a snapshot of the working tree taken the way a checkpoint takes it (temporary index, so
    /// untracked files are part of it and the user's index is not touched). Tree against tree is what makes untracked files appear as
    /// new files and makes a checkpoint comparable at all (its untracked files exist in no index). Caller holds the gate.
    /// </summary>
    private async Task<Result<string>> DiffToWorkingTreeAsync(string baseTree, string? pathPattern, CancellationToken ct)
    {
        if (pathPattern is not null && !PathPattern().IsMatch(pathPattern))
            return Result<string>.Fail("git.invalid_pathspec", $"Unsupported path pattern: {pathPattern}");
        var current = await SnapshotTreeAsync(ct);
        if (current.IsFailure) return Result<string>.Fail(current.Error!);

        // GitCli runs every command with --literal-pathspecs (a path named by the model is never a pattern), so git cannot be asked
        // for "*.cs". The changed files are listed first and the matching ones are passed literally; for a rename both names go in,
        // otherwise git could not pair them and the whole file would count as new.
        var paths = new List<string>();
        if (pathPattern is not null)
        {
            var suffix = pathPattern[1..];
            var names = await git.RunAsync(ct, "diff-tree", "-r", "-M", "--name-status", "-z", "--relative", baseTree, current.Value);
            if (!names.Ok) return Result<string>.Fail("git.diff_failed", names.Error);
            var tok = names.Stdout.Split('\0');
            for (var i = 0; i + 1 < tok.Length;)
            {
                var status = tok[i++];
                var first = tok[i++];
                var second = status.Length > 0 && status[0] is 'R' or 'C' && i < tok.Length ? tok[i++] : null;
                if (!(second ?? first).EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                paths.Add(first);
                if (second is not null) paths.Add(second);
            }
            if (paths.Count == 0) return string.Empty;
            if (paths.Count > MaxDiffPaths) paths.Clear();   // too many for a command line: diff everything, the reader filters
        }
        var args = new List<string> { "diff-tree", "-r", "-p", "-U0", "-M", "--no-color", "--no-ext-diff", "--no-textconv", "--relative", baseTree, current.Value };
        if (paths.Count > 0) { args.Add("--"); args.AddRange(paths); }
        var diff = await git.RunAsync(args, ct);
        return diff.Ok ? diff.Stdout : Result<string>.Fail("git.diff_failed", diff.Error);
    }

    private const int MaxDiffPaths = 1_000;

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
    private async Task<Result<string>> SnapshotTreeAsync(CancellationToken ct)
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

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* temp file */ }
    }

    private static string SanitizeLabel(string label)
    {
        var line = (label ?? "").Split('\n', 2)[0].Trim();
        if (line.Length > 200) line = line[..200];
        return line.Length == 0 ? "checkpoint" : line;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex IdPattern();

    // "*" and a file-name ending, such as "*.cs": the only pattern understood (matched here, not by git).
    [GeneratedRegex(@"^\*[A-Za-z0-9._-]+$")]
    private static partial Regex PathPattern();
}
