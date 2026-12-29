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
    private readonly WorkingTree files = new(git);
    private const string RefPrefix = "refs/ass/checkpoints/";

    private sealed record Known(string Id, string Tree, string Label, DateTimeOffset CreatedAt);

    // Guarded by the git gate. Trusted only while the newest ref still carries this id (another process may have added one).
    private Known? _newest;
    private bool _headSeen;

    public async Task<Result<Checkpoint>> CreateAsync(string label, CancellationToken ct)
    {
        label = SanitizeLabel(label);
        using var _ = await gate.EnterAsync(ct);
        var tree = await files.SnapshotAsync(ct);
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

        var current = await files.SnapshotAsync(ct);
        if (current.IsFailure) return Result<RestoreReport>.Fail(current.Error!);

        return await files.SwitchAsync(current.Value, snapTree, ct);
    }

    private static string SanitizeLabel(string label)
    {
        var line = (label ?? "").Split('\n', 2)[0].Trim();
        if (line.Length > 200) line = line[..200];
        return line.Length == 0 ? "checkpoint" : line;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex IdPattern();
}
