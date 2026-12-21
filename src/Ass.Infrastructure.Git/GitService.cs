using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Infrastructure.Git;

internal sealed partial class GitService(GitCli git, GitGate gate, WorktreeDirectorySetting? worktreeSetting = null) : IGitService
{
    private const string ExcludeHeader = "# Ass: likely secrets excluded from the baseline commit (user .gitignore untouched)";

    public async Task<bool> IsRepositoryAsync(CancellationToken ct)
    {
        using var _ = await gate.EnterAsync(ct);
        return await IsRepoCoreAsync(ct);
    }

    private async Task<bool> IsRepoCoreAsync(CancellationToken ct)
    {
        if (!Directory.Exists(git.WorkingDirectory)) return false;
        var r = await git.RunAsync(ct, "rev-parse", "--is-inside-work-tree");
        return r.Ok && r.Stdout.Trim() == "true";
    }

    public async Task<Result<GitInitResult>> InitAsync(CancellationToken ct)
    {
        using var _ = await gate.EnterAsync(ct);
        if (!Directory.Exists(git.WorkingDirectory))
            return Result<GitInitResult>.Fail("git.no_directory", "Working directory does not exist.");

        var already = await IsRepoCoreAsync(ct);
        if (!already)
        {
            var init = await git.RunAsync(ct, "init");
            if (!init.Ok) return Result<GitInitResult>.Fail("git.init_failed", init.Error);
            git.ResetCaches();
        }
        await AssStateExclude.EnsureAsync(git, ct);
        if (await git.HasHeadAsync(ct)) return new GitInitResult(already, null, []); // already has history: nothing to baseline

        var secrets = await DetectSecretsAsync(ct);
        if (secrets.IsFailure) return Result<GitInitResult>.Fail(secrets.Error!);
        if (secrets.Value.Count > 0)
        {
            var ex = await AppendExcludesAsync(secrets.Value, ct);
            if (ex.IsFailure) return Result<GitInitResult>.Fail(ex.Error!);
        }

        var add = await git.RunAsync(ct, "add", "-A", "--", ".");
        if (!add.Ok) return Result<GitInitResult>.Fail("git.add_failed", add.Error);
        var commit = await git.RunAsync(
            [.. await IdentityArgsAsync(ct), "commit", "--allow-empty", "--no-verify", "-m", "Ass baseline"], ct);
        if (!commit.Ok) return Result<GitInitResult>.Fail("git.commit_failed", commit.Error);
        var head = await git.RunAsync(ct, "rev-parse", "HEAD");
        return new GitInitResult(already, head.Ok ? head.Stdout.Trim() : null, secrets.Value);
    }

    private async Task<Result<List<string>>> DetectSecretsAsync(CancellationToken ct)
    {
        var r = await git.RunAsync(ct, "ls-files", "--others", "--exclude-standard", "-z");
        if (!r.Ok) return Result<List<string>>.Fail("git.ls_files_failed", r.Error);
        var found = new List<string>();
        foreach (var rel in r.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            ct.ThrowIfCancellationRequested();
            if (SecretScanner.IsSecretByName(rel) ||
                SecretScanner.IsSecretByContent(Path.Combine(git.WorkingDirectory, rel)))
                found.Add(rel);
        }
        return found;
    }

    private async Task<Result> AppendExcludesAsync(List<string> files, CancellationToken ct)
    {
        var path = await git.InfoExcludePathAsync(ct);
        if (path is null) return Result.Fail("git.exclude_failed", "Cannot locate .git/info/exclude.");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var existing = File.Exists(path) ? File.ReadAllText(path) : "";
            var present = existing.Split('\n').Select(l => l.TrimEnd('\r')).ToHashSet();
            var lines = new List<string>();
            if (!present.Contains(ExcludeHeader)) lines.Add(ExcludeHeader);
            lines.AddRange(files.Select(EscapeForIgnore).Where(l => !present.Contains(l)));
            if (lines.Count == 0) return Result.Ok();
            var prefix = existing.Length > 0 && !existing.EndsWith('\n') ? "\n" : "";
            File.AppendAllText(path, prefix + string.Join('\n', lines) + "\n");
            return Result.Ok();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Result.Fail("git.exclude_failed", $"Cannot write .git/info/exclude: {ex.Message}");
        }
    }

    private static string EscapeForIgnore(string rel)
    {
        var sb = new System.Text.StringBuilder("/");
        foreach (var c in rel)
        {
            if (c is '*' or '?' or '[' or '\\') sb.Append('\\');
            sb.Append(c);
        }
        var s = sb.ToString();
        // Trailing spaces are significant only when escaped.
        return s.EndsWith(' ') ? s[..^1] + "\\ " : s;
    }

    /// <summary>Uses -c identity only when the user has none configured, so user commits keep their own identity.</summary>
    private async Task<string[]> IdentityArgsAsync(CancellationToken ct)
    {
        // One process for both keys. Output is "<key> <value>" per line, keys lower-cased by git; the last value of a key wins.
        var r = await git.RunAsync(ct, "config", "--get-regexp", @"^user\.(name|email)$");
        string name = "", mail = "";
        if (r.Ok)
            foreach (var line in r.Stdout.Split('\n'))
            {
                var l = line.TrimEnd('\r');
                if (l.StartsWith("user.name", StringComparison.Ordinal)) name = l["user.name".Length..].Trim();
                else if (l.StartsWith("user.email", StringComparison.Ordinal)) mail = l["user.email".Length..].Trim();
            }
        return name.Length > 0 && mail.Length > 0 ? ["-c", "commit.gpgsign=false"] : GitCli.AssIdentity;
    }

    public async Task<Result<GitStatus>> StatusAsync(CancellationToken ct)
    {
        using var _ = await gate.EnterAsync(ct);
        var r = await git.RunAsync(["status", "--porcelain=v2", "-z", "--branch", "--untracked-files=all"], ct,
            new Dictionary<string, string> { ["GIT_OPTIONAL_LOCKS"] = "0" });
        return r.Ok ? StatusParser.Parse(r.Stdout) : Result<GitStatus>.Fail("git.status_failed", r.Error);
    }

    public async Task<Result<string>> DiffAsync(string? path, bool staged, CancellationToken ct)
    {
        using var _ = await gate.EnterAsync(ct);
        var args = new List<string> { "diff", "--no-color", "--no-ext-diff" };
        if (staged) args.Add("--cached");
        args.Add("--");
        if (path is not null)
        {
            var rel = git.NormalizeRelative(path);
            if (rel is null) return Result<string>.Fail("path.outside_root", $"Path is outside the repository: {path}");
            args.Add(rel);
        }
        var r = await git.RunAsync(args, ct, new Dictionary<string, string> { ["GIT_OPTIONAL_LOCKS"] = "0" });
        return r.Ok ? r.Stdout : Result<string>.Fail("git.diff_failed", r.Error);
    }

    public async Task<Result<string>> DiffPathsAsync(IReadOnlyList<string> paths, bool staged, CancellationToken ct)
    {
        if (paths.Count == 0) return string.Empty;
        var args = new List<string> { "diff", "--no-color", "--no-ext-diff" };
        if (staged) args.Add("--cached");
        args.Add("--");
        foreach (var path in paths)
        {
            var rel = git.NormalizeRelative(path);
            if (rel is null) return Result<string>.Fail("path.outside_root", $"Path is outside the repository: {path}");
            args.Add(rel);
        }
        using var _ = await gate.EnterAsync(ct);
        var r = await git.RunAsync(args, ct, new Dictionary<string, string> { ["GIT_OPTIONAL_LOCKS"] = "0" });
        return r.Ok ? r.Stdout : Result<string>.Fail("git.diff_failed", r.Error);
    }

    /// <summary>
    /// Staged and unstaged changes in one process: <c>git diff HEAD</c> compares the working tree with the last commit, which is what
    /// <c>git add -A</c> followed by a commit records for tracked files. (Two calls of <see cref="DiffAsync"/> cannot overlap: both wait
    /// for the same gate.) Without a commit there is no HEAD to compare with, so that case keeps the two diffs, under one gate entry.
    /// </summary>
    public async Task<Result<string>> DiffAllAsync(CancellationToken ct)
    {
        using var _ = await gate.EnterAsync(ct);
        var env = new Dictionary<string, string> { ["GIT_OPTIONAL_LOCKS"] = "0" };
        var r = await git.RunAsync(["diff", "--no-color", "--no-ext-diff", "HEAD", "--"], ct, env);
        if (r.Ok) return r.Stdout;
        if (await git.HasHeadAsync(ct)) return Result<string>.Fail("git.diff_failed", r.Error);

        var unstaged = await git.RunAsync(["diff", "--no-color", "--no-ext-diff", "--"], ct, env);
        if (!unstaged.Ok) return Result<string>.Fail("git.diff_failed", unstaged.Error);
        var staged = await git.RunAsync(["diff", "--no-color", "--no-ext-diff", "--cached", "--"], ct, env);
        if (!staged.Ok) return Result<string>.Fail("git.diff_failed", staged.Error);
        if (staged.Stdout.Length == 0) return unstaged.Stdout;
        return unstaged.Stdout.Length == 0 ? staged.Stdout : unstaged.Stdout + "\n" + staged.Stdout;
    }

    public async Task<Result<string>> CommitAsync(string message, IReadOnlyList<string>? paths, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(message))
            return Result<string>.Fail("git.empty_message", "Commit message must not be empty.");
        var rels = new List<string>();
        if (paths is { Count: > 0 })
            foreach (var p in paths)
            {
                var rel = git.NormalizeRelative(p);
                if (rel is null) return Result<string>.Fail("path.outside_root", $"Path is outside the repository: {p}");
                rels.Add(rel);
            }

        using var _ = await gate.EnterAsync(ct);
        await AssStateExclude.EnsureAsync(git, ct);
        var add = rels.Count == 0
            ? await git.RunAsync(ct, "add", "-A", "--", ".")
            : await git.RunAsync([.. new[] { "add", "-A", "--" }, .. rels], ct);
        if (!add.Ok) return Result<string>.Fail("git.add_failed", add.Error);

        var diffArgs = new List<string> { "diff", "--cached", "--quiet", "--" };
        diffArgs.AddRange(rels);
        var pending = await git.RunAsync(diffArgs, ct);
        if (pending.ExitCode == 0) return Result<string>.Fail("git.nothing_to_commit", "Nothing to commit.");
        if (pending.ExitCode != 1) return Result<string>.Fail("git.diff_failed", pending.Error);

        var args = new List<string>(await IdentityArgsAsync(ct)) { "commit", "-m", message };
        if (rels.Count > 0) { args.Add("--only"); args.Add("--"); args.AddRange(rels); }
        var commit = await git.RunAsync(args, ct);
        if (!commit.Ok) return Result<string>.Fail("git.commit_failed", commit.Error);
        var head = await git.RunAsync(ct, "rev-parse", "HEAD");
        return head.Ok ? head.Stdout.Trim() : Result<string>.Fail("git.rev_parse_failed", head.Error);
    }

    public async Task<Result> CreateBranchAsync(string name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('-'))
            return Result.Fail("git.invalid_branch", $"Invalid branch name: {name}");
        using var _ = await gate.EnterAsync(ct);
        var check = await git.RunAsync(ct, "check-ref-format", "--branch", name);
        if (!check.Ok) return Result.Fail("git.invalid_branch", $"Invalid branch name: {name}");
        var r = await git.RunAsync(ct, "switch", "-c", name);
        return r.Ok ? Result.Ok() : Result.Fail("git.branch_failed", r.Error);
    }
}
