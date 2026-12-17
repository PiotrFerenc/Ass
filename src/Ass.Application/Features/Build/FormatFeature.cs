using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Build;

public sealed record FormatIssue(string Path, int? Line, int? Column, string Code, string Message);

/// <summary>
/// Preview of <c>dotnet format --verify-no-changes</c> limited to Files. PreviewId is null when nothing needs formatting.
/// Hashes (content hash per file at preview time) make the apply step fail when files changed meanwhile.
/// </summary>
public sealed record FormatPreview(string? PreviewId, string? Project, IReadOnlyList<string> Files, IReadOnlyList<FormatIssue> Issues, int IssueCount,
    int Omitted, bool Succeeded, int ExitCode, bool TimedOut, string? RawTail, IReadOnlyDictionary<string, string> Hashes);

public sealed record FormatApplied(IReadOnlyList<string> Files, string Diff, bool DiffAvailable);

/// <summary>Read-only: reports which formatting changes (.editorconfig respected) dotnet format would make in the given files.</summary>
public sealed record PreviewFormatQuery(IReadOnlyList<string> Files, string? Project = null)
    : IRequest<Result<FormatPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(FormatCommands.ValidateFiles(Files), BuildCommands.ValidateProject(Project));
}

/// <summary>Mutating: runs <c>dotnet format</c> on the files of a previous preview. Needs user approval (the tool is in the approval list).</summary>
public sealed record ApplyFormatCommand(FormatPreview Preview) : IRequest<Result<FormatApplied>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Preview is null || Preview.PreviewId is null
        ? Error.Of(Guard.InvalidCode, "'Preview' must be a preview that needs formatting.")
        : Guard.First(FormatCommands.ValidateFiles(Preview.Files), BuildCommands.ValidateProject(Preview.Project));
}

/// <summary>In-memory store of format previews (one per preview id, newest 16).</summary>
public sealed class FormatPreviewStore
{
    private const int Capacity = 16;
    private readonly object _gate = new();
    private readonly Dictionary<string, FormatPreview> _items = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public void Store(FormatPreview p)
    {
        if (p.PreviewId is null) return;
        lock (_gate)
        {
            if (!_items.ContainsKey(p.PreviewId)) _order.Enqueue(p.PreviewId);
            _items[p.PreviewId] = p;
            while (_order.Count > Capacity) _items.Remove(_order.Dequeue());
        }
    }

    public FormatPreview? Get(string id) { lock (_gate) return _items.GetValueOrDefault(id); }
    public void Clear() { lock (_gate) { _items.Clear(); _order.Clear(); } }
}

public static class FormatCommands
{
    public const int MaxFiles = 50;

    public static Error? ValidateFiles(IReadOnlyList<string>? files)
    {
        if (files is null || files.Count == 0) return Error.Of(Guard.InvalidCode, "'files' must list at least one file.");
        if (files.Count > MaxFiles) return Error.Of(Guard.InvalidCode, $"'files' may contain at most {MaxFiles} entries.");
        foreach (var f in files)
        {
            var e = BuildCommands.ValidateProject(f);
            if (e is not null || string.IsNullOrWhiteSpace(f)) return Error.Of(Guard.InvalidCode, $"Invalid file path '{f}': use workspace-relative paths with letters, digits and . _ - / + @ only.");
            if (!f.Trim().EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return Error.Of(Guard.InvalidCode, $"'{f}' is not a .cs file.");
        }
        return null;
    }

    /// <summary>Read-only verification. Starts with "dotnet format --verify-no-changes", the only dotnet format form on the allow list.</summary>
    public static string Verify(string? project, IReadOnlyList<string> files) =>
        "dotnet format --verify-no-changes" + Target(project) + " --no-restore --include " + string.Join(' ', files.Select(f => f.Trim()));

    /// <summary>Writes the formatting. Not on the allow list (needs approval).</summary>
    public static string Apply(string? project, IReadOnlyList<string> files) =>
        "dotnet format" + Target(project) + " --no-restore --include " + string.Join(' ', files.Select(f => f.Trim()));

    private static string Target(string? project) => string.IsNullOrWhiteSpace(project) ? "" : " " + project.Trim();
}

/// <summary>Parses <c>path(line,col): error WHITESPACE: Fix whitespace formatting. ... [project]</c> lines of dotnet format.</summary>
public static class FormatOutputParser
{
    public const int MaxIssues = 100;

    private static readonly Regex Line = new(@"^\s*(?<file>.+?)\((?<line>\d+),(?<col>\d+)\)\s*:\s*(?:error|warning)\s+(?<code>[A-Za-z][A-Za-z0-9]*)\s*:\s*(?<msg>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex ProjectSuffix = new(@"\s\[[^\[\]]+\.(?:csproj|vbproj|fsproj|proj)\]\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static (IReadOnlyList<FormatIssue> Issues, int Total) Parse(string? output, string? root, int max = MaxIssues)
    {
        var all = new List<FormatIssue>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in (output ?? "").Split('\n'))
        {
            var text = raw.TrimEnd('\r');
            if (text.Length < 10 || text.Length > 4000) continue;
            Match m;
            try { m = Line.Match(text); } catch (RegexMatchTimeoutException) { continue; }
            if (!m.Success) continue;
            var msg = m.Groups["msg"].Value.Trim();
            try { msg = ProjectSuffix.Replace(msg, "").TrimEnd(); } catch (RegexMatchTimeoutException) { }
            if (msg.Length > 300) msg = msg[..300] + "...";
            var issue = new FormatIssue(MSBuildOutputParser.Relative(m.Groups["file"].Value, root), int.Parse(m.Groups["line"].Value), int.Parse(m.Groups["col"].Value),
                m.Groups["code"].Value.ToUpperInvariant(), msg);
            if (seen.Add($"{issue.Path}|{issue.Line}|{issue.Column}|{issue.Code}|{issue.Message}")) all.Add(issue);
        }
        return (all.Take(Math.Max(0, max)).ToList(), all.Count);
    }
}

internal static class FormatRunner
{
    private const int MaxOutputBytes = 1024 * 1024;

    /// <summary>Runs a format command. Allow always runs; RequireApproval only when <paramref name="approved"/> (the caller is an approved tool); Deny never.</summary>
    public static async Task<Result<(ShellResult Shell, string? Root)>> Run(string command, string? project, bool approved, IShellRunner runner, ICommandPolicy policy,
        ISettingsProvider settingsProvider, IWorkspaceRoot? workspace, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(project) && workspace is not null)
        {
            var resolved = workspace.Resolve(project.Trim());
            if (resolved.IsFailure) return Result<(ShellResult, string?)>.Fail(resolved.Error!);
        }
        var evaluation = policy.Evaluate(command);
        if (evaluation.Decision == CommandDecision.Deny || (evaluation.Decision == CommandDecision.RequireApproval && !approved))
            return Result<(ShellResult, string?)>.Fail("command.denied", evaluation.Reason ?? "The command is not allowed by policy.");
        var settings = await settingsProvider.LoadAsync(ct);
        var timeout = settings.ShellTimeout > BuildRunner.MaxTimeout ? BuildRunner.MaxTimeout : settings.ShellTimeout;
        var r = await runner.RunAsync(new ShellRequest(command, null, timeout, MaxOutputBytes), ct);
        return r.IsFailure ? Result<(ShellResult, string?)>.Fail(r.Error!) : Result<(ShellResult, string?)>.Ok((r.Value, workspace?.RootPath));
    }

    public static async Task<Dictionary<string, string>> Hashes(IFileSystem files, IEnumerable<string> paths, CancellationToken ct)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in paths)
        {
            var f = await files.ReadAsync(p.Trim(), null, null, ct);
            d[p.Trim()] = f.IsSuccess ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(f.Value.Text))) : "";
        }
        return d;
    }
}

internal sealed class PreviewFormatHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IFileSystem files, IWorkspaceRoot? workspace = null)
    : IRequestHandler<PreviewFormatQuery, Result<FormatPreview>>
{
    public async ValueTask<Result<FormatPreview>> Handle(PreviewFormatQuery r, CancellationToken ct)
    {
        var list = r.Files.Select(f => f.Trim()).Distinct(StringComparer.Ordinal).ToList();
        foreach (var f in list)
        {
            var exists = await files.ReadAsync(f, null, 1, ct);
            if (exists.IsFailure) return Result<FormatPreview>.Fail(exists.Error!);
        }
        var run = await FormatRunner.Run(FormatCommands.Verify(r.Project, list), r.Project, approved: false, runner, policy, settings, workspace, ct);
        if (run.IsFailure) return Result<FormatPreview>.Fail(run.Error!);
        var (shell, root) = run.Value;
        var (issues, total) = FormatOutputParser.Parse(shell.Output, root);
        var clean = shell.ExitCode == 0 && !shell.TimedOut;
        // dotnet format --verify-no-changes exits with 2 when files would change; other non-zero codes are real failures.
        var needs = !shell.TimedOut && total > 0 && shell.ExitCode != 0;
        var failed = !clean && !needs;
        string? id = null;
        IReadOnlyDictionary<string, string> hashes = new Dictionary<string, string>();
        if (needs)
        {
            id = "fmt-" + Guid.NewGuid().ToString("N")[..8];
            hashes = await FormatRunner.Hashes(files, list, ct);
        }
        return Result<FormatPreview>.Ok(new FormatPreview(id, r.Project?.Trim(), list, issues, total, total - issues.Count, !failed, shell.ExitCode, shell.TimedOut,
            failed ? BuildRunner.Tail(shell.Output) : null, hashes));
    }
}

internal sealed class ApplyFormatHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IFileSystem files, IGitService git, IWorkspaceRoot? workspace = null)
    : IRequestHandler<ApplyFormatCommand, Result<FormatApplied>>
{
    public async ValueTask<Result<FormatApplied>> Handle(ApplyFormatCommand c, CancellationToken ct)
    {
        var p = c.Preview;
        var now = await FormatRunner.Hashes(files, p.Files, ct);
        foreach (var f in p.Files)
            if (!p.Hashes.TryGetValue(f, out var h) || h != now[f])
                return Result<FormatApplied>.Fail("format.stale", $"'{f}' changed since the preview. Call the format preview again.");

        var run = await FormatRunner.Run(FormatCommands.Apply(p.Project, p.Files), p.Project, approved: true, runner, policy, settings, workspace, ct);
        if (run.IsFailure) return Result<FormatApplied>.Fail(run.Error!);
        var shell = run.Value.Shell;
        if (shell.TimedOut) return Result<FormatApplied>.Fail("format.timeout", "dotnet format timed out and was killed.");
        if (shell.ExitCode != 0) return Result<FormatApplied>.Fail("format.failed", $"dotnet format failed (exit code {shell.ExitCode}): {BuildRunner.Tail(shell.Output) ?? "no output"}");

        var diff = new StringBuilder();
        var any = false;
        foreach (var f in p.Files)
        {
            var d = await git.DiffAsync(f, false, ct);
            if (d.IsSuccess && !string.IsNullOrWhiteSpace(d.Value)) { any = true; diff.AppendLine(d.Value.TrimEnd()); }
        }
        return Result<FormatApplied>.Ok(new FormatApplied(p.Files, diff.ToString().TrimEnd(), any));
    }
}
