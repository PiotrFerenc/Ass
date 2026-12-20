using System.Text;
using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Build;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.NuGet;

public sealed record SearchReport(IReadOnlyList<PackageSearchHit> Hits, IReadOnlyList<string> Problems);
public sealed record PackageListReport(IReadOnlyList<OutdatedPackage> Outdated, int OmittedOutdated,
    IReadOnlyList<VulnerablePackage> Vulnerable, int OmittedVulnerable, bool VulnerabilitiesChecked, IReadOnlyList<string> Problems);
public sealed record FileChange(string Path, string Diff);
public sealed record NuGetAddReport(bool Succeeded, int ExitCode, bool TimedOut, string Command, IReadOnlyList<FileChange> Changes, string? OutputTail);

/// <summary>Read-only: <c>dotnet package search</c> (network: only the query text is sent to the configured NuGet sources).</summary>
public sealed record NuGetSearchQuery(string Query, int? Take = null, bool Prerelease = false)
    : IRequest<Result<SearchReport>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(NuGetCommands.ValidateQuery(Query), NuGetCommands.ValidateTake(Take));
}

/// <summary>Read-only: outdated (and optionally vulnerable) packages of the solution or one project, via <c>dotnet list package</c>.</summary>
public sealed record NuGetListOutdatedQuery(string? Project = null, bool IncludePrerelease = false, bool IncludeVulnerable = true, bool IncludeTransitive = false)
    : IRequest<Result<PackageListReport>>, IValidatableRequest
{
    public Error? Validate() => BuildCommands.ValidateProject(Project);
}

/// <summary>Mutating (user approval in the agent layer): <c>dotnet add &lt;project&gt; package</c>. The project must be inside the workspace.</summary>
public sealed record NuGetAddCommand(string Project, string PackageId, string? Version = null, bool Prerelease = false)
    : IRequest<Result<NuGetAddReport>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(NuGetCommands.ValidateAddProject(Project), NuGetCommands.ValidatePackageId(PackageId),
        NuGetCommands.ValidateVersion(Version),
        Version is not null && Prerelease ? Error.Of(Guard.InvalidCode, "Use either 'version' or 'prerelease', not both.") : null);
}

/// <summary>Command line construction and argument validation for the NuGet tools.</summary>
public static class NuGetCommands
{
    public const int DefaultTake = 20, MaxTake = 100, MaxItems = 200;
    private static readonly Regex QueryChars = new(@"^[A-Za-z0-9_. \-]{1,100}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex IdChars = new(@"^[A-Za-z0-9_][A-Za-z0-9_.\-]{0,99}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex VersionChars = new(@"^[0-9][0-9A-Za-z.\-+]{0,63}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly string[] ProjectExtensions = [".csproj", ".fsproj", ".vbproj"];

    public static Error? ValidateQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return Error.Of(Guard.InvalidCode, "'query' must not be empty.");
        var q = query.Trim();
        return QueryChars.IsMatch(q) && !q.StartsWith('-')
            ? null : Error.Of(Guard.InvalidCode, "'query' may only contain letters, digits, spaces and . _ - (max 100 characters).");
    }

    public static Error? ValidateTake(int? take) =>
        take is null or (>= 1 and <= MaxTake) ? null : Error.Of(Guard.InvalidCode, $"'take' must be between 1 and {MaxTake}.");

    public static Error? ValidatePackageId(string? id) =>
        id is not null && IdChars.IsMatch(id.Trim()) ? null : Error.Of(Guard.InvalidCode, "'package_id' must be a NuGet package id (letters, digits, . _ -).");

    public static Error? ValidateVersion(string? version) =>
        string.IsNullOrWhiteSpace(version) || VersionChars.IsMatch(version.Trim())
            ? null : Error.Of(Guard.InvalidCode, "'version' must be an exact version such as 13.0.3 or 1.0.0-beta.1.");

    public static Error? ValidateAddProject(string? project)
    {
        var e = Guard.First(Guard.NotBlank(project, "project"), BuildCommands.ValidateProject(project));
        if (e is not null) return e;
        return ProjectExtensions.Any(x => project!.Trim().EndsWith(x, StringComparison.OrdinalIgnoreCase))
            ? null : Error.Of(Guard.InvalidCode, "'project' must be a project file (.csproj, .fsproj or .vbproj) relative to the workspace root.");
    }

    public static string Search(string query, int? take, bool prerelease) =>
        $"dotnet package search \"{query.Trim()}\" --take {take ?? DefaultTake}{(prerelease ? " --prerelease" : "")} --format json --verbosity detailed";

    public static string ListOutdated(string? project, bool prerelease) =>
        $"dotnet list{Target(project)} package --outdated{(prerelease ? " --include-prerelease" : "")} --format json";

    public static string ListVulnerable(string? project, bool transitive) =>
        $"dotnet list{Target(project)} package --vulnerable{(transitive ? " --include-transitive" : "")} --format json";

    public static string Add(string project, string packageId, string? version, bool prerelease) =>
        $"dotnet add {project.Trim()} package {packageId.Trim()}"
        + (string.IsNullOrWhiteSpace(version) ? "" : " --version " + version.Trim()) + (prerelease ? " --prerelease" : "");

    private static string Target(string? project) => string.IsNullOrWhiteSpace(project) ? "" : " " + project.Trim();
}

internal sealed class NuGetSearchHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings)
    : IRequestHandler<NuGetSearchQuery, Result<SearchReport>>
{
    public async ValueTask<Result<SearchReport>> Handle(NuGetSearchQuery r, CancellationToken ct)
    {
        var run = await BuildRunner.Run(NuGetCommands.Search(r.Query, r.Take, r.Prerelease), null, runner, policy, settings, null, ct);
        if (run.IsFailure) return Result<SearchReport>.Fail(run.Error!);
        var shell = run.Value.Shell;
        if (shell.TimedOut) return Result<SearchReport>.Fail("nuget.timeout", "The package search timed out.");
        var parsed = NuGetOutputParser.ParseSearch(shell.Output);
        if (parsed is null || (shell.ExitCode != 0 && parsed.Hits.Count == 0 && parsed.Problems.Count == 0))
            return Result<SearchReport>.Fail("nuget.failed", $"dotnet package search failed (exit code {shell.ExitCode}): {BuildRunner.Tail(shell.Output) ?? "no output"}");
        return Result<SearchReport>.Ok(new SearchReport(parsed.Hits, parsed.Problems));
    }
}

internal sealed class NuGetListOutdatedHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IWorkspaceRoot? workspace = null)
    : IRequestHandler<NuGetListOutdatedQuery, Result<PackageListReport>>
{
    public async ValueTask<Result<PackageListReport>> Handle(NuGetListOutdatedQuery r, CancellationToken ct)
    {
        var outdated = await Run(NuGetCommands.ListOutdated(r.Project, r.IncludePrerelease), r.Project, ct);
        if (outdated.IsFailure) return Result<PackageListReport>.Fail(outdated.Error!);
        PackageListOutput? vulnerable = null;
        if (r.IncludeVulnerable)
        {
            var v = await Run(NuGetCommands.ListVulnerable(r.Project, r.IncludeTransitive), r.Project, ct);
            if (v.IsFailure) return Result<PackageListReport>.Fail(v.Error!);
            vulnerable = v.Value;
        }
        var problems = outdated.Value.Problems.Concat(vulnerable?.Problems ?? []).Distinct().ToList();
        var o = outdated.Value.Outdated;
        var vul = vulnerable?.Vulnerable ?? [];
        return Result<PackageListReport>.Ok(new PackageListReport(
            o.Take(NuGetCommands.MaxItems).ToList(), Math.Max(0, o.Count - NuGetCommands.MaxItems),
            vul.Take(NuGetCommands.MaxItems).ToList(), Math.Max(0, vul.Count - NuGetCommands.MaxItems), r.IncludeVulnerable, problems));
    }

    private async Task<Result<PackageListOutput>> Run(string command, string? project, CancellationToken ct)
    {
        var run = await BuildRunner.Run(command, project, runner, policy, settings, workspace, ct);
        if (run.IsFailure) return Result<PackageListOutput>.Fail(run.Error!);
        var (shell, root) = run.Value;
        if (shell.TimedOut) return Result<PackageListOutput>.Fail("nuget.timeout", "The package query timed out.");
        var parsed = NuGetOutputParser.ParseList(shell.Output, root);
        if (parsed is null || (shell.ExitCode != 0 && parsed.Problems.Count == 0 && parsed.Outdated.Count == 0 && parsed.Vulnerable.Count == 0))
            return Result<PackageListOutput>.Fail("nuget.failed", $"dotnet list package failed (exit code {shell.ExitCode}): {BuildRunner.Tail(shell.Output) ?? "no output"}");
        return Result<PackageListOutput>.Ok(parsed);
    }
}

internal sealed class NuGetAddHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settingsProvider, IFileSystem files, IWorkspaceRoot? workspace = null)
    : IRequestHandler<NuGetAddCommand, Result<NuGetAddReport>>
{
    private static readonly string[] PropsFiles = ["Directory.Packages.props", "Directory.Build.props"];

    public async ValueTask<Result<NuGetAddReport>> Handle(NuGetAddCommand r, CancellationToken ct)
    {
        var project = r.Project.Trim();
        if (workspace is not null)
        {
            var resolved = workspace.Resolve(project);
            if (resolved.IsFailure) return Result<NuGetAddReport>.Fail(resolved.Error!);
            project = workspace.ToRelative(resolved.Value).Replace('\\', '/');
        }
        var command = NuGetCommands.Add(project, r.PackageId, r.Version, r.Prerelease);
        // The user approved this exact tool call, so "requires approval" is fine here; only a hard deny stops it.
        var evaluation = policy.Evaluate(command);
        if (evaluation.Decision == CommandDecision.Deny)
            return Result<NuGetAddReport>.Fail("command.denied", evaluation.Reason ?? "The command is not allowed by policy.");

        var before = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in CandidateFiles(project)) await Snapshot(path, before, ct);
        if (!before.ContainsKey(project)) return Result<NuGetAddReport>.Fail("path.not_found", $"Project file not found: {project}");

        var settings = await settingsProvider.LoadAsync(ct);
        var timeout = settings.ShellTimeout > BuildRunner.MaxTimeout ? BuildRunner.MaxTimeout : settings.ShellTimeout;
        var run = await runner.RunAsync(new ShellRequest(command, null, timeout, 256 * 1024), ct);
        if (run.IsFailure) return Result<NuGetAddReport>.Fail(run.Error!);
        var shell = run.Value;

        var changes = new List<FileChange>();
        foreach (var (path, text) in before)
        {
            var after = new Dictionary<string, string>(StringComparer.Ordinal);
            await Snapshot(path, after, ct);
            if (after.TryGetValue(path, out var now) && now != text) changes.Add(new FileChange(path, LineDiff.Unified(path, text, now)));
        }
        var ok = shell.ExitCode == 0 && !shell.TimedOut;
        return Result<NuGetAddReport>.Ok(new NuGetAddReport(ok, shell.ExitCode, shell.TimedOut, command, changes, ok ? null : BuildRunner.Tail(shell.Output)));
    }

    private async Task Snapshot(string path, Dictionary<string, string> into, CancellationToken ct)
    {
        var read = await files.ReadAsync(path, null, null, ct);
        if (read.IsSuccess && !read.Value.Truncated) into[path] = read.Value.Text;
    }

    /// <summary>The project file plus central package / build props files in its directory and ancestors (they may receive the PackageReference).</summary>
    private static IEnumerable<string> CandidateFiles(string project)
    {
        yield return project;
        var parts = project.Split('/');
        for (var depth = parts.Length - 1; depth >= 0; depth--)
            foreach (var props in PropsFiles) yield return string.Join('/', parts.Take(depth).Append(props));
    }
}

/// <summary>Minimal line diff (LCS) for small XML files; prints changed lines only.</summary>
internal static class LineDiff
{
    private const int MaxLines = 3000;

    public static string Unified(string path, string before, string after)
    {
        var a = before.Replace("\r\n", "\n").Split('\n');
        var b = after.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder().AppendLine($"--- {path}").AppendLine($"+++ {path}");
        if (a.Length > MaxLines || b.Length > MaxLines) return sb.Append("(file too large to diff)").ToString();

        // Only changed lines are printed, so the common head and tail can be cut off first. A one-line change in a
        // 3000-line file then needs a 2x2 table instead of 3001x3001.
        var head = 0;
        while (head < a.Length && head < b.Length && a[head] == b[head]) head++;
        var tail = 0;
        while (tail < a.Length - head && tail < b.Length - head && a[a.Length - 1 - tail] == b[b.Length - 1 - tail]) tail++;
        int n = a.Length - head - tail, m = b.Length - head - tail;

        var lcs = new int[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
                lcs[i, j] = a[head + i] == b[head + j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        int x = 0, y = 0;
        while (x < n || y < m)
        {
            if (x < n && y < m && a[head + x] == b[head + y]) { x++; y++; }
            else if (y < m && (x == n || lcs[x, y + 1] >= lcs[x + 1, y])) sb.Append("+ ").AppendLine(b[head + y++].TrimEnd('\r'));
            else sb.Append("- ").AppendLine(a[head + x++].TrimEnd('\r'));
        }
        return sb.ToString().TrimEnd();
    }
}
