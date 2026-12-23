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

/// <summary>One executed <c>dotnet add package</c>.</summary>
public sealed record NuGetAddStep(string Command, bool Succeeded, int ExitCode, bool TimedOut, string? OutputTail);

/// <summary>Steps = the commands that ran, the last one may have failed; NotRun = the commands after it; Changes = what all steps together changed.</summary>
public sealed record NuGetAddReport(IReadOnlyList<NuGetAddStep> Steps, IReadOnlyList<string> NotRun, IReadOnlyList<FileChange> Changes);

/// <summary>One package for one project.</summary>
public sealed record PackageToAdd(string Project, string PackageId, string? Version = null, bool Prerelease = false);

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

/// <summary>Mutating (user approval in the agent layer): <c>dotnet add &lt;project&gt; package</c> for every entry, in order. Everything that can be
/// checked is checked first; the first command that fails ends the call. The projects must be inside the workspace.</summary>
public sealed record NuGetAddCommand(IReadOnlyList<PackageToAdd> Packages)
    : IRequest<Result<NuGetAddReport>>, IMutatingRequest, IValidatableRequest
{
    public const int MaxPackages = 50;

    public Error? Validate()
    {
        if (Guard.List(Packages, "packages", MaxPackages) is { } invalid) return invalid;
        for (var i = 0; i < Packages.Count; i++)
            if (Validate(Packages[i]) is { } error) return Error.Of(error.Code, $"Package {i + 1}: {error.Message}");
        return Packages.GroupBy(p => (p.Project.Trim(), p.PackageId.Trim().ToLowerInvariant())).FirstOrDefault(g => g.Count() > 1) is { } twice
            ? Error.Of(Guard.InvalidCode, $"'{twice.First().PackageId.Trim()}' is listed twice for '{twice.Key.Item1}'.") : null;
    }

    private static Error? Validate(PackageToAdd? p) => p is null ? Error.Of(Guard.InvalidCode, "The entry is empty.")
        : Guard.First(NuGetCommands.ValidateAddProject(p.Project), NuGetCommands.ValidatePackageId(p.PackageId), NuGetCommands.ValidateVersion(p.Version),
            !string.IsNullOrWhiteSpace(p.Version) && p.Prerelease ? Error.Of(Guard.InvalidCode, "Use either 'version' or 'prerelease', not both.") : null);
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

    public static string Add(PackageToAdd p) => Add(p.Project, p.PackageId, p.Version, p.Prerelease);

    public static string Add(string project, string packageId, string? version, bool prerelease) =>
        $"dotnet add {project.Trim()} package {packageId.Trim()}"
        + (string.IsNullOrWhiteSpace(version) ? "" : " --version " + version.Trim()) + (prerelease ? " --prerelease" : "");

    private static string Target(string? project) => string.IsNullOrWhiteSpace(project) ? "" : " " + project.Trim();
}

internal sealed class NuGetSearchHandler(CommandExecutor commands)
    : IRequestHandler<NuGetSearchQuery, Result<SearchReport>>
{
    public async ValueTask<Result<SearchReport>> Handle(NuGetSearchQuery r, CancellationToken ct)
    {
        var run = await commands.RunAsync(new CommandSpec(NuGetCommands.Search(r.Query, r.Take, r.Prerelease)), ct);
        if (run.IsFailure) return Result<SearchReport>.Fail(run.Error!);
        var shell = run.Value.Shell;
        if (shell.TimedOut) return Result<SearchReport>.Fail("nuget.timeout", "The package search timed out.");
        var parsed = NuGetOutputParser.ParseSearch(shell.Output);
        if (parsed is null || (shell.ExitCode != 0 && parsed.Hits.Count == 0 && parsed.Problems.Count == 0))
            return Result<SearchReport>.Fail("nuget.failed", $"dotnet package search failed (exit code {shell.ExitCode}): {run.Value.Tail() ?? "no output"}");
        return Result<SearchReport>.Ok(new SearchReport(parsed.Hits, parsed.Problems));
    }
}

internal sealed class NuGetListOutdatedHandler(CommandExecutor commands)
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
        var run = await commands.RunAsync(new CommandSpec(command) { Paths = [project] }, ct);
        if (run.IsFailure) return Result<PackageListOutput>.Fail(run.Error!);
        var (shell, root) = run.Value;
        if (shell.TimedOut) return Result<PackageListOutput>.Fail("nuget.timeout", "The package query timed out.");
        var parsed = NuGetOutputParser.ParseList(shell.Output, root);
        if (parsed is null || (shell.ExitCode != 0 && parsed.Problems.Count == 0 && parsed.Outdated.Count == 0 && parsed.Vulnerable.Count == 0))
            return Result<PackageListOutput>.Fail("nuget.failed", $"dotnet list package failed (exit code {shell.ExitCode}): {run.Value.Tail() ?? "no output"}");
        return Result<PackageListOutput>.Ok(parsed);
    }
}

internal sealed class NuGetAddHandler(CommandExecutor commands, IFileSystem files, IWorkspaceRoot? workspace = null)
    : IRequestHandler<NuGetAddCommand, Result<NuGetAddReport>>
{
    private static readonly string[] PropsFiles = ["Directory.Packages.props", "Directory.Build.props"];

    public async ValueTask<Result<NuGetAddReport>> Handle(NuGetAddCommand r, CancellationToken ct)
    {
        var specs = new List<CommandSpec>();
        var before = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var package in r.Packages)
        {
            var project = package.Project.Trim();
            if (workspace is not null)
            {
                var resolved = workspace.Resolve(project);
                if (resolved.IsFailure) return Result<NuGetAddReport>.Fail(resolved.Error!);
                project = workspace.ToRelative(resolved.Value).Replace('\\', '/');
            }
            foreach (var path in CandidateFiles(project)) if (!before.ContainsKey(path)) await Snapshot(path, before, ct);
            if (!before.ContainsKey(project)) return Result<NuGetAddReport>.Fail("path.not_found", $"Project file not found: {project}");

            // The user approved this exact tool call, so "requires approval" is fine here; only a hard deny stops it.
            var spec = new CommandSpec(NuGetCommands.Add(package with { Project = project })) { Approved = true, MaxOutputBytes = 256 * 1024 };
            if (commands.Refusal(spec) is { } refused) return Result<NuGetAddReport>.Fail(refused);
            specs.Add(spec);
        }

        var steps = new List<NuGetAddStep>();
        foreach (var spec in specs)
        {
            var run = await commands.RunAsync(spec, ct);
            // A command that could not even start is an error of the call only while nothing was changed yet.
            if (run.IsFailure && steps.Count == 0) return Result<NuGetAddReport>.Fail(run.Error!);
            steps.Add(run.IsFailure
                ? new NuGetAddStep(spec.Command, false, -1, false, run.Error!.Message)
                : new NuGetAddStep(spec.Command, run.Value.Succeeded, run.Value.Shell.ExitCode, run.Value.Shell.TimedOut, run.Value.Succeeded ? null : run.Value.Tail()));
            if (!steps[^1].Succeeded) break;
        }

        var changes = new List<FileChange>();
        foreach (var (path, text) in before)
        {
            var after = new Dictionary<string, string>(StringComparer.Ordinal);
            await Snapshot(path, after, ct);
            if (after.TryGetValue(path, out var now) && now != text) changes.Add(new FileChange(path, UnifiedDiff.Create(path, text, now).Diff.TrimEnd()));
        }
        return Result<NuGetAddReport>.Ok(new NuGetAddReport(steps, specs.Skip(steps.Count).Select(s => s.Command).ToList(), changes));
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
