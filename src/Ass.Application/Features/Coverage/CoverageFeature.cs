using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Build;
using Ass.Application.Features.Git;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Coverage;

/// <summary>Which collector a workspace offers, read from the text of its project and props files.</summary>
public enum CoverageCollector { None, Coverlet, MicrosoftCodeCoverage, MicrosoftTestingPlatform }

/// <summary>
/// The package names that make coverage measurable, and what each needs on the <c>dotnet test</c> command line.
/// coverlet.collector is the primary one. Microsoft's VSTest collector (package Microsoft.CodeCoverage) writes the same Cobertura
/// elements with its documented "Format=Cobertura" switch. The Microsoft.Testing.Platform extension has another command line
/// (<c>-- --coverage</c>) and is recognised but not driven.
/// </summary>
public static class CoverageCollectors
{
    public const string CoverletPackage = "coverlet.collector";
    public const string MicrosoftPackage = "Microsoft.CodeCoverage";
    public const string TestingPlatformPackage = "Microsoft.Testing.Extensions.CodeCoverage";

    /// <summary>Texts whose presence in a project, props or targets file switches the coverage tools on.</summary>
    public static IReadOnlyList<string> Markers => [CoverletPackage, MicrosoftPackage, TestingPlatformPackage];

    /// <summary>coverlet wins when several are referenced; the Microsoft VSTest collector comes before the Testing Platform extension.</summary>
    public static CoverageCollector Detect(IEnumerable<string> projectFileContents)
    {
        var found = CoverageCollector.None;
        foreach (var text in projectFileContents)
        {
            if (text.Contains(CoverletPackage, StringComparison.OrdinalIgnoreCase)) return CoverageCollector.Coverlet;
            if (text.Contains(MicrosoftPackage, StringComparison.OrdinalIgnoreCase)) found = CoverageCollector.MicrosoftCodeCoverage;
            else if (found == CoverageCollector.None && text.Contains(TestingPlatformPackage, StringComparison.OrdinalIgnoreCase)) found = CoverageCollector.MicrosoftTestingPlatform;
        }
        return found;
    }

    /// <summary>The value of <c>--collect</c>; null when the collector cannot be driven through it.</summary>
    public static string? CollectArgument(CoverageCollector collector) => collector switch
    {
        // Nothing detected: the tool was offered because some file names a collector, so try the primary one; a missing collector
        // then shows as "no coverage report", with the hint what to reference.
        CoverageCollector.Coverlet or CoverageCollector.None => "XPlat Code Coverage",
        CoverageCollector.MicrosoftCodeCoverage => "Code Coverage;Format=Cobertura",
        _ => null,
    };

    public static string Name(CoverageCollector collector) => collector switch
    {
        CoverageCollector.MicrosoftCodeCoverage => "Microsoft.CodeCoverage",
        CoverageCollector.MicrosoftTestingPlatform => TestingPlatformPackage,
        _ => "coverlet",
    };
}

/// <summary>
/// Result of <c>coverage_run</c>. <paramref name="Coverage"/> is null when no report was produced (build failed, timeout, collector
/// missing): then <paramref name="Note"/> says why and the previously stored result is left as it was.
/// </summary>
public sealed record CoverageRunReport(TestReport Tests, CoverageSummary? Coverage, string? Note, int Reports);

/// <summary>
/// Runs the tests under a coverage collector and stores the merged result. Read-only towards the user's sources, like
/// <see cref="RunTestsQuery"/>: same arguments, same command policy, same timeout.
/// </summary>
public sealed record CoverageRunQuery(string? Project = null, string? Filter = null)
    : IRequest<Result<CoverageRunReport>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(BuildCommands.ValidateProject(Project), BuildCommands.ValidateFilter(Filter));
}

public enum CoverageReportMode { Summary, File, Gaps }

/// <summary>Uncovered lines of one file. When the file changed since the measurement the ranges are withheld: the line numbers would be wrong.</summary>
public sealed record CoverageFileDetail(string Path, string Project, SourceState State, CoverageCount Count, string UncoveredRanges, IReadOnlyList<PartialBranch> PartialBranches);

/// <summary>
/// Members that are not, or only partly, covered, ordered by uncovered lines. <paramref name="ChangedFiles"/> were skipped because
/// their content is no longer the measured one, <paramref name="UnreadableFiles"/> because no outline could be made, and
/// <paramref name="FilesNotExamined"/> files with gaps were left out by the bound on files.
/// </summary>
public sealed record CoverageGapsDetail(IReadOnlyList<CoverageGap> Gaps, int Omitted, int FilesExamined, int FilesNotExamined,
    IReadOnlyList<string> ChangedFiles, IReadOnlyList<string> UnreadableFiles);

/// <summary>Answer of <c>coverage_report</c>: exactly one of the three parts is set, according to the mode.</summary>
public sealed record CoverageReport(CoverageRunInfo Run, string? Scope, CoverageSummary? Summary, CoverageFileDetail? File, CoverageGapsDetail? Gaps);

/// <summary>
/// Reads the stored result of the last <c>coverage_run</c>; runs nothing. Path = a source file, a directory or a project file
/// (null = everything). With <see cref="CoverageReportMode.Summary"/> and no path this is what a user-facing command needs to show
/// the numbers without a model call.
/// </summary>
public sealed record CoverageReportQuery(string? Path = null, CoverageReportMode Mode = CoverageReportMode.Summary)
    : IRequest<Result<CoverageReport>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NoNul(Path, "path"),
        Path is { Length: > 1000 } ? Error.Of(Guard.InvalidCode, "'path' is too long.") : null,
        Mode == CoverageReportMode.File && string.IsNullOrWhiteSpace(Path) ? Error.Of(Guard.InvalidCode, "mode 'file' needs 'path': the source file to show.") : null,
        !Enum.IsDefined(Mode) ? Error.Of(Guard.InvalidCode, "'mode' must be summary, file or gaps.") : null);
}

/// <summary>
/// Coverage of the changed lines of one file. Only lines the coverage data knows (lines with a sequence point) count:
/// <paramref name="Coverable"/> of the <paramref name="ChangedLines"/> are such lines and <paramref name="Covered"/> of those were executed.
/// For a file that changed after the measurement only the state is meaningful.
/// </summary>
public sealed record DiffFileCoverage(string Path, SourceState State, int ChangedLines, int Coverable, int Covered, string UncoveredRanges, IReadOnlyList<PartialBranch> PartialBranches);

/// <summary>
/// Coverage of what changed since <paramref name="Base"/>. The totals count only files whose content is still the measured one;
/// <paramref name="StaleFiles"/> counts the others. <paramref name="NotMeasured"/> are changed C# files the measurement does not know
/// (test code, files without executable lines, projects no test loaded); <paramref name="Ignored"/> counts non-C# and generated files.
/// </summary>
public sealed record CoverageDiffReport(CoverageRunInfo Run, string Base, IReadOnlyList<DiffFileCoverage> Files, int Covered, int Coverable,
    int StaleFiles, IReadOnlyList<string> NotMeasured, int Ignored);

/// <summary>
/// Coverage of changed lines only. Base: "head" (default; uncommitted changes, untracked files included), "checkpoint" (since the
/// newest Ass checkpoint, i.e. what the last turn that changed files did) or a branch / commit.
/// </summary>
public sealed record CoverageDiffQuery(string? Base = null) : IRequest<Result<CoverageDiffReport>>, IValidatableRequest
{
    public const string Head = "head", Checkpoint = "checkpoint";

    public Error? Validate() => string.IsNullOrWhiteSpace(Base) ? null : GitWorktreeRules.Ref(Base.Trim(), "base");
}

/// <summary>Loading the stored result and choosing the files a path stands for; shared by the report and diff handlers.</summary>
internal static class CoverageScope
{
    public const string NoResultCode = "coverage.no_result";

    public static async Task<Result<CoverageData>> LoadAsync(ICoverageStore store, CancellationToken ct)
    {
        var text = await store.LoadAsync(ct).ConfigureAwait(false);
        if (text.IsFailure) return Result<CoverageData>.Fail(text.Error!);
        return text.Value is null
            ? Result<CoverageData>.Fail(NoResultCode, "No coverage has been measured in this workspace yet. Call coverage_run first.")
            : CoverageSerializer.Deserialize(text.Value);
    }

    /// <summary>The measured files under <paramref name="path"/>: the file itself, the files of a project file, or everything below a directory.</summary>
    public static Result<(string? Scope, IReadOnlyList<CoverageFile> Files, bool IsFile)> Select(CoverageData data, string? path, IWorkspaceRoot? root)
    {
        if (string.IsNullOrWhiteSpace(path)) return (null, data.Files, false);
        string rel;
        if (root is not null)
        {
            var resolved = root.Resolve(path.Trim());
            if (resolved.IsFailure) return Result<(string?, IReadOnlyList<CoverageFile>, bool)>.Fail(resolved.Error!);
            rel = root.ToRelative(resolved.Value);
        }
        else rel = path.Trim();
        rel = rel.Replace('\\', '/');
        while (rel.StartsWith("./", StringComparison.Ordinal)) rel = rel[2..];
        rel = rel.TrimEnd('/');
        if (rel is "" or ".") return (null, data.Files, false);

        var exact = data.Files.Where(f => f.Path.Equals(rel, StringComparison.Ordinal)).ToList();
        if (exact.Count > 0) return (rel, exact, true);
        List<CoverageFile> files = [];
        if (rel.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
        {
            files = data.Files.Where(f => f.Project.Equals(rel, StringComparison.Ordinal)).ToList();
            if (files.Count == 0) { var slash = rel.LastIndexOf('/'); rel = slash < 0 ? "" : rel[..slash]; }
        }
        if (files.Count == 0) files = rel.Length == 0 ? data.Files.ToList() : data.Files.Where(f => f.Path.StartsWith(rel + "/", StringComparison.Ordinal)).ToList();
        return files.Count > 0 ? (path.Trim().Replace('\\', '/').TrimEnd('/'), files, false)
            : Result<(string?, IReadOnlyList<CoverageFile>, bool)>.Fail("coverage.not_measured",
                $"The stored coverage result has no source file at or under '{path.Trim()}'. It only knows code that a measured test run loaded: no test projects, no generated code, no files without executable lines. coverage_report without 'path' shows what was measured.");
    }
}

internal sealed class CoverageRunHandler(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settings, IFileSystem files, ICoverageStore store,
    IWorkspaceRoot? workspace = null, TimeProvider? clock = null) : IRequestHandler<CoverageRunQuery, Result<CoverageRunReport>>
{
    private const int MaxProjects = 300;
    private const int MaxConcurrentReads = 8;
    private static readonly string[] SharedBuildFiles = ["Directory.Packages.props", "Directory.Build.props", "Directory.Build.targets"];

    public async ValueTask<Result<CoverageRunReport>> Handle(CoverageRunQuery r, CancellationToken ct)
    {
        var (projects, contents) = await ReadProjectsAsync(ct).ConfigureAwait(false);
        var collector = CoverageCollectors.Detect(contents);
        if (CoverageCollectors.CollectArgument(collector) is not { } collect)
            return Result<CoverageRunReport>.Fail("coverage.unsupported_collector",
                $"The test projects use {CoverageCollectors.TestingPlatformPackage} (Microsoft.Testing.Platform), which coverage_run cannot drive. Reference the '{CoverageCollectors.CoverletPackage}' package in the test projects instead (nuget_add).");

        // The policy judges the command run_tests would run; the two switches added below are fixed by this handler.
        var testCommand = BuildCommands.Test(r.Project, r.Filter);
        var begun = store.BeginRun();
        if (begun.IsFailure) return Result<CoverageRunReport>.Fail(begun.Error!);
        var run = begun.Value;
        try
        {
            var command = $"{testCommand} --collect:\"{collect}\" --results-directory \"{run.RelativePath}\"";
            var ran = await BuildRunner.Run(command, r.Project, runner, policy, settings, workspace, ct, policyCommand: testCommand).ConfigureAwait(false);
            if (ran.IsFailure) return Result<CoverageRunReport>.Fail(ran.Error!);
            var (shell, root) = ran.Value;
            var tests = BuildRunner.ReportTests(shell, root);

            var raw = store.RawReports(run);
            if (raw.Count == 0) return new CoverageRunReport(tests, null, WhyNoReport(tests, shell.Output), 0);

            var stamps = new Dictionary<string, SourceStamp?>(StringComparer.Ordinal);
            SourceStamp? StampOf(string relative) => stamps.TryGetValue(relative, out var s) ? s : stamps[relative] = store.Stamp(relative);
            var rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(store.RootPath));
            var merger = new CoberturaMerger(rootPath, full => StampOf(full[(rootPath.Length + 1)..].Replace('\\', '/')) is not null);
            foreach (var report in raw)
            {
                ct.ThrowIfCancellationRequested();
                using var stream = report.Open();
                var added = merger.Add(stream, report.Length, report.Name, ct);
                if (added.IsFailure) return Result<CoverageRunReport>.Fail(added.Error!);
            }

            var now = (clock ?? TimeProvider.System).GetUtcNow();
            var byDepth = projects.OrderByDescending(p => p.Dir.Length).ToList();
            var measured = new List<CoverageFile>();
            foreach (var f in merger.Build())
            {
                // A file that cannot be fingerprinted (gone, or behind a link that leaves the workspace) cannot be reported reliably.
                if (StampOf(f.Path) is not { } stamp) continue;
                var owner = byDepth.FirstOrDefault(p => p.Dir.Length == 0
                    || (f.Path.Length > p.Dir.Length && f.Path[p.Dir.Length] == '/' && f.Path.StartsWith(p.Dir, StringComparison.OrdinalIgnoreCase)));
                if (owner is { IsTest: true }) continue;   // the tests themselves are not what is being measured
                measured.Add(new CoverageFile(f.Path, owner?.Path ?? "", stamp, f.Lines, f.Branches));
            }

            var data = new CoverageData(now, Blank(r.Project), Blank(r.Filter), CoverageCollectors.Name(collector), ToolVersion,
                new CoverageTestOutcome(tests.Succeeded, tests.TimedOut, tests.Tests.Passed, tests.Tests.Failed, tests.Tests.Skipped, tests.Tests.Total), measured);
            var saved = await store.SaveAsync(CoverageSerializer.Serialize(data), ct).ConfigureAwait(false);
            if (saved.IsFailure) return Result<CoverageRunReport>.Fail(saved.Error!);
            return new CoverageRunReport(tests, CoverageAnalysis.Summarize(data, data.Files, null, now), null, merger.Reports);
        }
        finally
        {
            // Also on cancellation and timeout: a half-written report must never be picked up by a later run.
            store.EndRun(run);
        }
    }

    internal static string ToolVersion => typeof(CoverageRunHandler).Assembly.GetName().Version?.ToString() ?? "0";

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string WhyNoReport(TestReport tests, string output)
    {
        const string kept = " The previously stored coverage result, if any, is unchanged.";
        if (tests.BuildFailed) return "No coverage was collected because the build failed." + kept;
        if (tests.TimedOut) return "No coverage was collected because the test run timed out (coverage makes tests slower): measure one test project, or raise Ass:ShellTimeout." + kept;
        if (output.Contains("data collector", StringComparison.OrdinalIgnoreCase) || output.Contains("datacollector", StringComparison.OrdinalIgnoreCase))
            return $"No coverage was collected: the test run could not find the collector. Reference the '{CoverageCollectors.CoverletPackage}' package in every test project (nuget_add)." + kept;
        return $"No coverage report was produced. Either no test project ran, or the test projects do not reference '{CoverageCollectors.CoverletPackage}'." + kept;
    }

    /// <summary>The project files of the workspace (who owns which source file, which are tests) and every text that may name a collector. Best effort.</summary>
    private async Task<(IReadOnlyList<TestProjectInfo> Projects, IReadOnlyList<string> Contents)> ReadProjectsAsync(CancellationToken ct)
    {
        var glob = await files.GlobAsync("**/*.csproj", ct).ConfigureAwait(false);
        var paths = glob.IsSuccess ? glob.Value.Select(m => m.Path).Take(MaxProjects).ToList() : [];
        var read = await Bounded.MapAsync(paths, MaxConcurrentReads, async p => (Path: p, File: await files.ReadAsync(p, null, null, ct).ConfigureAwait(false)), ct).ConfigureAwait(false);
        var projectTexts = read.Where(x => x.File.IsSuccess).Select(x => (x.Path, x.File.Value.Text)).ToList();
        var contents = projectTexts.Select(x => x.Text).ToList();
        foreach (var shared in SharedBuildFiles)
        {
            var exists = await files.ExistsAsync(shared, ct).ConfigureAwait(false);
            if (exists.IsFailure || exists.Value != PathKind.File) continue;
            var text = await files.ReadAsync(shared, null, null, ct).ConfigureAwait(false);
            if (text.IsSuccess) contents.Add(text.Value.Text);
        }
        return (TestMapping.ParseProjects(projectTexts), contents);
    }
}

internal sealed class CoverageReportHandler(ICoverageStore store, ICodeNavigation navigation, IWorkspaceRoot? workspace = null, TimeProvider? clock = null)
    : IRequestHandler<CoverageReportQuery, Result<CoverageReport>>
{
    /// <summary>Most members listed by the gaps mode.</summary>
    internal const int MaxGaps = 30;
    /// <summary>Most files the gaps mode parses (those with the most uncovered lines first).</summary>
    internal const int MaxGapFiles = 60;

    public async ValueTask<Result<CoverageReport>> Handle(CoverageReportQuery r, CancellationToken ct)
    {
        var loaded = await CoverageScope.LoadAsync(store, ct).ConfigureAwait(false);
        if (loaded.IsFailure) return Result<CoverageReport>.Fail(loaded.Error!);
        var data = loaded.Value;
        var selected = CoverageScope.Select(data, r.Path, workspace);
        if (selected.IsFailure) return Result<CoverageReport>.Fail(selected.Error!);
        var (scope, files, isFile) = selected.Value;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var info = CoverageAnalysis.Info(data, now);
        SourceState State(CoverageFile f) => store.Check(f.Path, f.Stamp, data.MeasuredAt);

        switch (r.Mode)
        {
            case CoverageReportMode.File:
                if (!isFile)
                    return Result<CoverageReport>.Fail("coverage.not_a_file", $"mode 'file' needs the path of one measured source file; '{r.Path!.Trim()}' covers {files.Count} files. Use mode 'summary' or 'gaps' for a directory or project.");
                var file = files[0];
                var state = State(file);
                var unchanged = state == SourceState.Unchanged;
                return new CoverageReport(info, file.Path, null, new CoverageFileDetail(file.Path, file.Project, state, CoverageCount.Of(file),
                    unchanged ? CoverageAnalysis.Ranges(file.Lines.Where(l => l.Hits == 0).Select(l => l.Line), file.Lines.Where(l => l.Hits > 0).Select(l => l.Line)) : "",
                    unchanged ? CoverageAnalysis.PartialBranches(file) : []), null);

            case CoverageReportMode.Gaps:
                return new CoverageReport(info, scope, null, null, await GapsAsync(files, State, ct).ConfigureAwait(false));

            default:
                return new CoverageReport(info, scope, CoverageAnalysis.Summarize(data, files, scope, now, State), null, null);
        }
    }

    private async Task<CoverageGapsDetail> GapsAsync(IReadOnlyList<CoverageFile> files, Func<CoverageFile, SourceState> state, CancellationToken ct)
    {
        var candidates = files.Where(f => f.UncoveredLines > 0 || f.Branches.Any(b => b.Covered < b.Total))
            .OrderByDescending(f => f.UncoveredLines).ThenBy(f => f.Path, StringComparer.Ordinal).ToList();
        var gaps = new List<CoverageGap>();
        var changed = new List<string>();
        var unreadable = new List<string>();
        var examined = 0;
        foreach (var file in candidates)
        {
            if (examined >= MaxGapFiles) break;
            ct.ThrowIfCancellationRequested();
            // Declarations are read from the file as it is now, so they only line up with the measured lines of an unchanged file.
            if (state(file) != SourceState.Unchanged) { changed.Add(file.Path); continue; }
            examined++;
            var outline = await navigation.GetOutlineAsync(file.Path, ct).ConfigureAwait(false);
            if (outline.IsFailure) { unreadable.Add(file.Path); continue; }
            gaps.AddRange(CoverageGaps.Find(file, outline.Value));
        }
        var ordered = gaps.OrderByDescending(g => g.UncoveredLines).ThenByDescending(g => g.PartialBranches)
            .ThenBy(g => g.Path, StringComparer.Ordinal).ThenBy(g => g.StartLine).ToList();
        var shown = ordered.Take(MaxGaps).ToList();
        return new CoverageGapsDetail(shown, ordered.Count - shown.Count, examined, Math.Max(0, candidates.Count - examined - changed.Count), changed, unreadable);
    }
}

internal sealed class CoverageDiffHandler(ICoverageStore store, ICheckpointService checkpoints, TimeProvider? clock = null)
    : IRequestHandler<CoverageDiffQuery, Result<CoverageDiffReport>>
{
    private const string CSharpFiles = "*.cs";

    public async ValueTask<Result<CoverageDiffReport>> Handle(CoverageDiffQuery r, CancellationToken ct)
    {
        var loaded = await CoverageScope.LoadAsync(store, ct).ConfigureAwait(false);
        if (loaded.IsFailure) return Result<CoverageDiffReport>.Fail(loaded.Error!);
        var data = loaded.Value;

        var requested = string.IsNullOrWhiteSpace(r.Base) ? CoverageDiffQuery.Head : r.Base.Trim();
        Result<string> diff;
        string label;
        if (requested.Equals(CoverageDiffQuery.Checkpoint, StringComparison.OrdinalIgnoreCase))
        {
            // The newest checkpoint is the one /undo would restore: the state before the last turn that changed files.
            var list = await checkpoints.ListAsync(ct).ConfigureAwait(false);
            if (list.IsFailure) return Result<CoverageDiffReport>.Fail(list.Error!);
            if (list.Value.Count == 0)
                return Result<CoverageDiffReport>.Fail("coverage.no_checkpoint", "There is no checkpoint yet (one is taken before the first change of a turn). Use base 'head' instead.");
            var newest = list.Value[0];
            label = $"the last checkpoint ({newest.Label})";
            diff = await checkpoints.DiffSinceCheckpointAsync(newest.Id, CSharpFiles, ct).ConfigureAwait(false);
        }
        else
        {
            var head = requested.Equals(CoverageDiffQuery.Head, StringComparison.OrdinalIgnoreCase);
            label = head ? "HEAD (uncommitted changes)" : requested;
            diff = await checkpoints.DiffWorkingTreeAsync(head ? "HEAD" : requested, CSharpFiles, ct).ConfigureAwait(false);
        }
        if (diff.IsFailure) return Result<CoverageDiffReport>.Fail(diff.Error!);

        var byPath = data.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var rows = new List<DiffFileCoverage>();
        var notMeasured = new List<string>();
        int ignored = 0, stale = 0, covered = 0, coverable = 0;
        foreach (var change in ChangedLines.Parse(diff.Value).OrderBy(c => c.Path, StringComparer.Ordinal))
        {
            if (!change.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || GeneratedCode.IsGenerated(change.Path)) { ignored++; continue; }
            if (!byPath.TryGetValue(change.Path, out var file)) { notMeasured.Add(change.Path); continue; }
            var state = store.Check(file.Path, file.Stamp, data.MeasuredAt);
            if (state != SourceState.Unchanged)
            {
                // Measured before this change: the line numbers of the data no longer belong to these lines.
                stale++;
                rows.Add(new DiffFileCoverage(file.Path, state, change.Lines.Count, 0, 0, "", []));
                continue;
            }
            var changed = change.Lines.ToHashSet();
            var hit = file.Lines.Where(l => changed.Contains(l.Line)).ToList();
            var fileCovered = hit.Count(l => l.Hits > 0);
            covered += fileCovered;
            coverable += hit.Count;
            rows.Add(new DiffFileCoverage(file.Path, state, change.Lines.Count, hit.Count, fileCovered,
                CoverageAnalysis.Ranges(hit.Where(l => l.Hits == 0).Select(l => l.Line), file.Lines.Where(l => l.Hits > 0).Select(l => l.Line)),
                CoverageAnalysis.PartialBranches(file).Where(b => changed.Contains(b.Line)).ToList()));
        }
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        return new CoverageDiffReport(CoverageAnalysis.Info(data, now), label, rows, covered, coverable, stale, notMeasured, ignored);
    }
}
