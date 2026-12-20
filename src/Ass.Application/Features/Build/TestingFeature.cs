using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Build;

/// <summary>Result of <c>dotnet test --list-tests</c>. Tests = names after the filter; Total = names before the filter.</summary>
public sealed record ListTestsReport(bool Succeeded, int ExitCode, bool TimedOut, IReadOnlyList<string> Tests, int Total, MSBuildReport Build, string? RawTail);

/// <summary>Read-only: lists the tests of the workspace or of one test project. Filter = case-insensitive substring of the test name (e.g. a class name).</summary>
public sealed record ListTestsQuery(string? Project = null, string? Filter = null)
    : IRequest<Result<ListTestsReport>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(BuildCommands.ValidateProject(Project), Guard.NoNul(Filter, nameof(Filter)),
        Filter is { Length: > 200 } ? Error.Of(Guard.InvalidCode, "'filter' must be at most 200 characters.") : null);
}

/// <summary>One executed test run of <see cref="RunAffectedTestsQuery"/>.</summary>
public sealed record AffectedRun(string Project, string? Filter, TestReport Report);

public sealed record AffectedTestsReport(IReadOnlyList<string> ChangedFiles, IReadOnlyList<AffectedRun> Runs, IReadOnlyList<string> Notes, int OmittedTargets);

/// <summary>
/// Read-only: maps changed files (explicit Paths, or git status when empty) to test projects and runs only those.
/// Narrow = also restrict every run to tests whose full name contains a changed type name (default: run the whole affected test project).
/// </summary>
public sealed record RunAffectedTestsQuery(IReadOnlyList<string>? Paths = null, bool Narrow = false)
    : IRequest<Result<AffectedTestsReport>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Paths?.Select(p => Guard.Path(p, "paths")).FirstOrDefault(e => e is not null),
        Paths is { Count: > 200 } ? Error.Of(Guard.InvalidCode, "'paths' may contain at most 200 entries.") : null);
}

/// <summary>A project file of the workspace: References are workspace-relative paths of referenced projects.</summary>
public sealed record TestProjectInfo(string Path, string Dir, IReadOnlyList<string> References, bool IsTest);

public sealed record TestRunTarget(string Project, string? Filter, string Reason);

public sealed record TestPlan(IReadOnlyList<TestRunTarget> Targets, IReadOnlyList<string> Notes, int OmittedTargets);

/// <summary>Pure mapping of changed files to the test projects/tests that have to run.</summary>
public static class TestMapping
{
    public const int MaxTargets = 8;

    private static readonly Regex ProjectRef = new(@"<ProjectReference\s[^>]*?Include\s*=\s*""(?<p>[^""]+)""", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex TestMarker = new(@"Microsoft\.NET\.Test\.Sdk|<IsTestProject>\s*true|Include\s*=\s*""(xunit|NUnit|MSTest|TUnit|Microsoft\.Testing\.Platform)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static IReadOnlyList<TestProjectInfo> ParseProjects(IEnumerable<(string Path, string Content)> projects) =>
        projects.Select(p =>
        {
            var path = Norm(p.Path);
            var dir = Dir(path);
            var refs = new List<string>();
            try
            {
                foreach (Match m in ProjectRef.Matches(p.Content))
                    refs.Add(Combine(dir, m.Groups["p"].Value.Replace('\\', '/')));
            }
            catch (RegexMatchTimeoutException) { }
            var isTest = false;
            try { isTest = TestMarker.IsMatch(p.Content); } catch (RegexMatchTimeoutException) { }
            return new TestProjectInfo(path, dir, refs, isTest);
        }).ToList();

    public static TestPlan Plan(IReadOnlyList<TestProjectInfo> projects, IEnumerable<string> changedFiles, bool narrow)
    {
        var notes = new List<string>();
        var byPath = projects.ToDictionary(p => p.Path, StringComparer.OrdinalIgnoreCase);
        // project -> (whole run needed, class-name hints)
        var wanted = new Dictionary<string, (bool Whole, SortedSet<string> Names, SortedSet<string> Why)>(StringComparer.OrdinalIgnoreCase);

        void Want(string project, string? name, string why)
        {
            if (!wanted.TryGetValue(project, out var w)) w = (false, [], []);
            if (name is null || !narrow) w.Whole = true; else w.Names.Add(name);
            w.Why.Add(why);
            wanted[project] = w;
        }

        // Deepest directory first (stable), so the first match is the owning project; computed once, not per changed file.
        var byDepth = projects.OrderByDescending(p => p.Dir.Length).ToList();
        // owner project -> test projects that depend on it; many changed files usually share one owner.
        var dependentsOf = new Dictionary<string, List<TestProjectInfo>>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in changedFiles.Select(Norm).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var isProjectFile = raw.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
            if (!isProjectFile && !raw.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) { notes.Add($"Ignored (not a C# or project file): {raw}"); continue; }
            var owner = byDepth.FirstOrDefault(p => p.Dir.Length == 0
                || (raw.Length > p.Dir.Length && raw[p.Dir.Length] == '/' && raw.StartsWith(p.Dir, StringComparison.OrdinalIgnoreCase)));
            if (owner is null) { notes.Add($"No project found for: {raw}"); continue; }

            var name = isProjectFile ? null : TypeName(raw);
            if (owner.IsTest) { Want(owner.Path, name, $"changed {raw}"); continue; }
            if (!dependentsOf.TryGetValue(owner.Path, out var dependents))
                dependentsOf[owner.Path] = dependents = projects.Where(p => p.IsTest && DependsOn(p, owner.Path, byPath)).ToList();
            if (dependents.Count == 0) notes.Add($"No test project references {owner.Path} (changed: {raw}).");
            foreach (var t in dependents) Want(t.Path, name, $"references {owner.Path}");
        }

        var targets = wanted.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv =>
        {
            var (whole, names, why) = kv.Value;
            var filter = whole || names.Count == 0 ? null : string.Join('|', names.Select(n => "FullyQualifiedName~" + n));
            return new TestRunTarget(kv.Key, filter, string.Join("; ", why.Take(3)));
        }).ToList();
        var omitted = Math.Max(0, targets.Count - MaxTargets);
        return new TestPlan(targets.Take(MaxTargets).ToList(), notes, omitted);
    }

    /// <summary>Command line for one affected run. The only place where '|' (OR of name filters) is produced; names are restricted to identifier characters.</summary>
    public static string Command(string project, string? filter)
    {
        var cmd = "dotnet test " + project + " --nologo";
        if (!string.IsNullOrEmpty(filter)) cmd += " --filter \"" + filter + "\"";
        return cmd;
    }

    internal static string? TypeName(string file)
    {
        var n = Path.GetFileName(file);
        var dot = n.IndexOf('.');
        if (dot > 0) n = n[..dot];
        n = new string(n.Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').ToArray());
        return n.Length >= 2 ? n : null;
    }

    private static bool DependsOn(TestProjectInfo p, string target, Dictionary<string, TestProjectInfo> byPath)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { p.Path };
        var stack = new Stack<TestProjectInfo>();
        stack.Push(p);
        while (stack.Count > 0)
        {
            foreach (var r in stack.Pop().References)
            {
                if (r.Equals(target, StringComparison.OrdinalIgnoreCase)) return true;
                if (seen.Add(r) && byPath.TryGetValue(r, out var next)) stack.Push(next);
            }
        }
        return false;
    }

    private static string Norm(string p)
    {
        p = p.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..];
        return p.TrimStart('/');
    }

    private static string Dir(string path) { var i = path.LastIndexOf('/'); return i < 0 ? "" : path[..i]; }

    private static string Combine(string dir, string rel)
    {
        var parts = new List<string>(dir.Length == 0 ? [] : dir.Split('/'));
        foreach (var seg in rel.Split('/'))
        {
            if (seg is "" or ".") continue;
            if (seg == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else parts.Add(seg);
        }
        return string.Join('/', parts);
    }
}

/// <summary>Parser for the output of <c>dotnet test --list-tests</c>.</summary>
public static class ListTestsOutputParser
{
    public static IReadOnlyList<string> Parse(string? output) => ParseLines(MSBuildOutputParser.SplitLines(output));

    internal static IReadOnlyList<string> ParseLines(IReadOnlyList<string> lines)
    {
        var tests = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var inList = false;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.Contains("The following Tests are available", StringComparison.OrdinalIgnoreCase)) { inList = true; continue; }
            if (!inList) continue;
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                var name = line.Trim();
                if (name.Length > 0 && seen.Add(name)) tests.Add(name);
            }
            else inList = false;
        }
        return tests;
    }
}

internal sealed class ListTestsHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IWorkspaceRoot? workspace = null)
    : IRequestHandler<ListTestsQuery, Result<ListTestsReport>>
{
    public async ValueTask<Result<ListTestsReport>> Handle(ListTestsQuery r, CancellationToken ct)
    {
        var command = "dotnet test" + (string.IsNullOrWhiteSpace(r.Project) ? "" : " " + r.Project.Trim()) + " --list-tests --nologo";
        var run = await BuildRunner.Run(command, r.Project, runner, policy, settings, workspace, ct);
        if (run.IsFailure) return Result<ListTestsReport>.Fail(run.Error!);
        var (shell, root) = run.Value;
        var lines = MSBuildOutputParser.SplitLines(shell.Output);   // split once for both parsers
        var all = ListTestsOutputParser.ParseLines(lines);
        var build = MSBuildOutputParser.ParseLines(lines, root);
        var filter = r.Filter?.Trim();
        var tests = string.IsNullOrEmpty(filter) ? all : all.Where(t => t.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        var ok = shell.ExitCode == 0 && !shell.TimedOut;
        return Result<ListTestsReport>.Ok(new ListTestsReport(ok, shell.ExitCode, shell.TimedOut, tests, all.Count, build,
            !ok && build.ErrorCount == 0 ? BuildRunner.Tail(shell.Output) : null));
    }
}

internal sealed class RunAffectedTestsHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IFileSystem files, IGitService git,
    IWorkspaceRoot? workspace = null) : IRequestHandler<RunAffectedTestsQuery, Result<AffectedTestsReport>>
{
    private const int MaxProjects = 300;
    private const int MaxConcurrentReads = 8;

    public async ValueTask<Result<AffectedTestsReport>> Handle(RunAffectedTestsQuery r, CancellationToken ct)
    {
        var changed = new List<string>();
        if (r.Paths is { Count: > 0 }) changed.AddRange(r.Paths);
        else
        {
            var st = await git.StatusAsync(ct);
            if (st.IsFailure) return Result<AffectedTestsReport>.Fail(st.Error!);
            changed.AddRange(st.Value.Entries.Select(e => { var i = e.Path.IndexOf(" -> ", StringComparison.Ordinal); return (i >= 0 ? e.Path[(i + 4)..] : e.Path).Trim('"'); }));
        }
        if (changed.Count == 0) return Result<AffectedTestsReport>.Ok(new AffectedTestsReport([], [], ["No changed files."], 0));

        var glob = await files.GlobAsync("**/*.csproj", ct);
        if (glob.IsFailure) return Result<AffectedTestsReport>.Fail(glob.Error!);
        var read = await Bounded.MapAsync(glob.Value.Take(MaxProjects).ToList(), MaxConcurrentReads,
            async m => (m.Path, File: await files.ReadAsync(m.Path, null, null, ct)), ct);
        var contents = read.Where(x => x.File.IsSuccess).Select(x => (x.Path, x.File.Value.Text)).ToList();
        var plan = TestMapping.Plan(TestMapping.ParseProjects(contents), changed, r.Narrow);
        var notes = plan.Notes.ToList();

        var runs = new List<AffectedRun>();
        foreach (var t in plan.Targets)
        {
            if (BuildCommands.ValidateProject(t.Project) is not null) { notes.Add($"Skipped project with unsupported characters in its path: {t.Project}"); continue; }
            var run = await BuildRunner.Run(TestMapping.Command(t.Project, t.Filter), t.Project, runner, policy, settings, workspace, ct);
            if (run.IsFailure) return Result<AffectedTestsReport>.Fail(run.Error!);
            var (shell, root) = run.Value;
            var lines = MSBuildOutputParser.SplitLines(shell.Output);   // split once for both parsers
            var build = MSBuildOutputParser.ParseLines(lines, root);
            var tests = DotnetTestOutputParser.ParseLines(lines, root);
            var ok = shell.ExitCode == 0 && !shell.TimedOut && tests.Failed == 0;
            var buildFailed = !ok && !tests.SummaryFound && tests.Failures.Count == 0 && build.ErrorCount > 0;
            runs.Add(new AffectedRun(t.Project, t.Filter, new TestReport(ok, shell.ExitCode, shell.TimedOut, buildFailed, tests, build,
                !ok && !buildFailed && tests.Failures.Count == 0 ? BuildRunner.Tail(shell.Output) : null)));
        }
        return Result<AffectedTestsReport>.Ok(new AffectedTestsReport(changed, runs, notes, plan.OmittedTargets));
    }
}
