using System.ComponentModel;
using System.Globalization;
using System.Text;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Coverage;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>
/// Coverage group: coverage_run measures (runs the tests under a collector and stores one merged result), coverage_report and
/// coverage_diff only read that result. Offered only when the workspace references a coverage collector (see <see cref="ToolFeatures"/>).
/// </summary>
internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> CoverageTools() =>
    [
        Fn(ToolNames.CoverageRun, "Runs 'dotnet test' with coverage collection (no approval; slower than run_tests) and stores the merged result for coverage_report and coverage_diff. Returns the test outcome, then line/branch totals per project and the files with the most uncovered lines.", CoverageRun),
        Fn(ToolNames.CoverageReport, "Reads the result of the last coverage_run (runs nothing): a summary, the uncovered line ranges of one file, or the uncovered methods under a path. Files changed since the measurement are flagged, not listed.", CoverageReport),
        Fn(ToolNames.CoverageDiff, "Coverage of changed lines only, from the last coverage_run: per changed C# file the covered/coverable changed lines and the uncovered ranges. Run coverage_run after the change first.", CoverageDiff),
    ];

    private async Task<string> CoverageRun([Description(TestProj)] string? project = null,
        [Description("VSTest filter, as for run_tests.")] string? filter = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new CoverageRunQuery(Blank(project), Blank(filter)), ct), CoverageToolOutput.Run);

    private async Task<string> CoverageReport([Description("Source file, directory or project, workspace-relative (default: everything measured).")] string? path = null,
        [Description("summary (default), file (uncovered line ranges; needs a file path) or gaps (uncovered methods).")] string? mode = null, CancellationToken ct = default)
    {
        if (CoverageToolOutput.ParseMode(mode) is not { } parsed)
            return ToolOutput.Error(Error.Of(Guard.InvalidCode, "'mode' must be summary, file or gaps."));
        return Render(await mediator.Send(new CoverageReportQuery(Blank(path), parsed), ct), CoverageToolOutput.Report);
    }

    private async Task<string> CoverageDiff([Description("head (default: uncommitted changes), checkpoint (since the last Ass checkpoint) or a branch/commit.")] string? @base = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new CoverageDiffQuery(Blank(@base)), ct), CoverageToolOutput.Diff);
}

/// <summary>
/// Renders coverage results as compact text. Public because the same text suits a user-facing command that shows the stored result
/// without a model call: send <see cref="CoverageReportQuery"/> and pass the answer to <see cref="Report"/>.
/// Every text names the age of the measurement and how its test run ended, so a number is never read on its own.
/// </summary>
public static class CoverageToolOutput
{
    private const string Rerun = "changed since measured; run coverage_run again";
    private const int MaxDiffFiles = 60, MaxListedNames = 8, MaxPartialBranches = 20, MaxRanges = 60;

    internal static CoverageReportMode? ParseMode(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch
    {
        "" or "summary" => CoverageReportMode.Summary,
        "file" => CoverageReportMode.File,
        "gaps" => CoverageReportMode.Gaps,
        _ => null,
    };

    public static string Run(CoverageRunReport r)
    {
        var sb = new StringBuilder();
        // The test outcome comes first and in the words of run_tests, so a failing run can never read like a passing one.
        sb.AppendLine(BuildToolOutput.Tests(r.Tests));
        sb.AppendLine();
        if (r.Coverage is not { } c) return ToolOutput.Bound(sb.Append(r.Note ?? "No coverage was collected.").ToString());
        if (!r.Tests.Succeeded)
            sb.AppendLine(r.Tests.TimedOut ? "The test run timed out: the coverage below is PARTIAL." : "The tests FAILED: the coverage below is that of a failing run.");
        sb.AppendLine($"Coverage stored ({r.Reports} report(s) merged, {c.Run.Collector}{Scope(c.Run)}).");
        AppendSummary(sb, c);
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    public static string Report(CoverageReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Header(r.Run));
        if (r.Summary is { } s)
        {
            if (s.Scope is not null) sb.AppendLine($"Scope: {s.Scope}");
            AppendSummary(sb, s);
        }
        else if (r.File is { } f) AppendFile(sb, f);
        else if (r.Gaps is { } g) AppendGaps(sb, r.Scope, g);
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    public static string Diff(CoverageDiffReport r)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Header(r.Run));
        sb.AppendLine($"Changes since {r.Base}:");
        var fresh = r.Files.Where(f => f.State == SourceState.Unchanged).ToList();
        if (r.Files.Count == 0)
        {
            sb.AppendLine(r.NotMeasured.Count == 0 ? "No changed C# source lines." : "No changed line lies in measured code.");
        }
        else if (fresh.Count == 0)
        {
            sb.AppendLine($"The measurement predates these changes: all {r.StaleFiles} changed measured file(s) were modified after it, so there is no meaningful number. Run coverage_run, then coverage_diff again.");
        }
        else
        {
            sb.AppendLine(r.Coverable == 0
                ? "None of the changed lines is coverable (declarations, comments, blank lines)."
                : $"{r.Covered} of {r.Coverable} changed coverable lines covered ({CoverageCount.Percent(r.Covered, r.Coverable)}).");
            if (r.StaleFiles > 0)
                sb.AppendLine($"NOT in this total: {r.StaleFiles} file(s) changed after the measurement. Run coverage_run again to include them.");
        }
        foreach (var f in r.Files.Take(MaxDiffFiles))
        {
            if (f.State != SourceState.Unchanged) { sb.AppendLine($"  {f.Path}: {StateText(f.State)}"); continue; }
            if (f.Coverable == 0) { sb.AppendLine($"  {f.Path}: {f.ChangedLines} changed line(s), none coverable"); continue; }
            sb.Append($"  {f.Path}: {f.Covered}/{f.Coverable} covered");
            if (f.UncoveredRanges.Length > 0) sb.Append($"; uncovered: {f.UncoveredRanges}");
            if (f.PartialBranches.Count > 0) sb.Append($"; partial branches: {Branches(f.PartialBranches)}");
            sb.AppendLine();
        }
        if (r.Files.Count > MaxDiffFiles) sb.AppendLine($"[{r.Files.Count - MaxDiffFiles} more changed file(s) omitted]");
        if (r.NotMeasured.Count > 0)
            sb.AppendLine($"Not in the coverage data ({r.NotMeasured.Count}; test code, files without executable lines, or code no measured test loaded): {Names(r.NotMeasured)}");
        if (r.Ignored > 0) sb.AppendLine($"Ignored: {r.Ignored} generated file(s).");
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    private static string Header(CoverageRunInfo run)
    {
        var t = run.Tests;
        var tests = t.TimedOut ? "its test run TIMED OUT (partial)"
            : t.Succeeded ? $"tests passed ({t.Passed})"
            : $"its tests FAILED ({t.Failed} failed of {t.Total})";
        return $"Coverage measured {CoverageAnalysis.Age(run.Age)} ({run.MeasuredAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC, {run.Collector}; {tests}{Scope(run)}).";
    }

    private static string Scope(CoverageRunInfo run) =>
        (run.Project is null ? "" : $"; only project {run.Project}") + (run.Filter is null ? "" : $"; only tests matching '{run.Filter}'");

    private static void AppendSummary(StringBuilder sb, CoverageSummary s)
    {
        if (s.Files == 0) { sb.AppendLine("No source file of the workspace was measured (only test code or generated code was loaded)."); return; }
        sb.AppendLine($"Total: lines {Rate(s.Total.CoveredLines, s.Total.Lines)}, branches {Rate(s.Total.CoveredBranches, s.Total.Branches)}, {s.Files} file(s).");
        if (s.ChangedFiles > 0)
            sb.AppendLine($"{s.ChangedFiles} of these file(s) changed since the measurement: their numbers describe the old content. Run coverage_run again.");
        if (s.Projects.Count > 1 || (s.Projects.Count == 1 && s.Projects[0].Project.Length > 0))
        {
            sb.AppendLine("Per project (lines | branches | files):");
            foreach (var p in s.Projects)
                sb.AppendLine($"  {(p.Project.Length == 0 ? "(no project)" : p.Project)}: {Rate(p.Count.CoveredLines, p.Count.Lines)} | {Rate(p.Count.CoveredBranches, p.Count.Branches)} | {p.Files}");
        }
        if (s.TopFiles.Count == 0) { sb.AppendLine("Every measured line is covered."); return; }
        sb.AppendLine("Most uncovered lines (uncovered | line coverage | file):");
        foreach (var f in s.TopFiles)
            sb.AppendLine($"  {f.Count.UncoveredLines} | {CoverageCount.Percent(f.Count.CoveredLines, f.Count.Lines)} | {f.Path}{(f.State == SourceState.Unchanged ? "" : $"  [{StateText(f.State)}]")}");
        if (s.OmittedFiles > 0) sb.AppendLine($"[{s.OmittedFiles} more file(s) with uncovered lines omitted; coverage_report with 'path' narrows, mode 'gaps' lists methods]");
    }

    private static void AppendFile(StringBuilder sb, CoverageFileDetail f)
    {
        sb.AppendLine($"{f.Path}{(f.Project.Length == 0 ? "" : $" ({f.Project})")}");
        if (f.State != SourceState.Unchanged)
        {
            // No ranges: after an edit the measured line numbers point at other code.
            sb.AppendLine($"This file {StateText(f.State)}. At the measurement it had: lines {Rate(f.Count.CoveredLines, f.Count.Lines)}, branches {Rate(f.Count.CoveredBranches, f.Count.Branches)}.");
            return;
        }
        sb.AppendLine($"Lines {Rate(f.Count.CoveredLines, f.Count.Lines)}, branches {Rate(f.Count.CoveredBranches, f.Count.Branches)}.");
        sb.AppendLine(f.UncoveredRanges.Length == 0 ? "Uncovered lines: none." : $"Uncovered lines: {Capped(f.UncoveredRanges)}");
        if (f.PartialBranches.Count > 0) sb.AppendLine($"Partially covered branches (line: taken/total): {Branches(f.PartialBranches)}");
    }

    private static void AppendGaps(StringBuilder sb, string? scope, CoverageGapsDetail g)
    {
        if (scope is not null) sb.AppendLine($"Scope: {scope}");
        if (g.Gaps.Count == 0) sb.AppendLine(g.FilesExamined == 0 && g.ChangedFiles.Count > 0 ? "No gaps can be listed: every file with uncovered lines changed since the measurement." : "No uncovered or partially covered member found.");
        else
        {
            sb.AppendLine("Uncovered members (uncovered/coverable lines | member | location):");
            foreach (var x in g.Gaps)
            {
                var what = x.UncoveredLines == 0 ? $"{x.PartialBranches} partial branch line(s)"
                    : x.UncoveredLines == x.Lines ? $"{x.UncoveredLines}/{x.Lines} never run"
                    : $"{x.UncoveredLines}/{x.Lines}" + (x.PartialBranches > 0 ? $" +{x.PartialBranches} partial branch line(s)" : "");
                var name = x.Kind == "Type" ? x.Name + " (code outside members: initializers, primary constructor)" : x.Name;
                sb.AppendLine($"  {what} | {name} | {x.Path}:{x.StartLine}-{x.EndLine}");
            }
            if (g.Omitted > 0) sb.AppendLine($"[{g.Omitted} more member(s) omitted; narrow with 'path']");
        }
        if (g.FilesNotExamined > 0) sb.AppendLine($"[{g.FilesNotExamined} more file(s) with uncovered lines not examined; narrow with 'path']");
        if (g.ChangedFiles.Count > 0) sb.AppendLine($"Skipped, {Rerun} ({g.ChangedFiles.Count}): {Names(g.ChangedFiles)}");
        if (g.UnreadableFiles.Count > 0) sb.AppendLine($"Skipped, no outline available ({g.UnreadableFiles.Count}): {Names(g.UnreadableFiles)}");
    }

    private static string StateText(SourceState state) => state == SourceState.Missing ? "was deleted or moved since measured; run coverage_run again" : Rerun;

    private static string Rate(int covered, int total) => $"{CoverageCount.Percent(covered, total)} ({covered}/{total})";

    private static string Branches(IReadOnlyList<PartialBranch> b) =>
        string.Join(", ", b.Take(MaxPartialBranches).Select(x => $"{x.Line}: {x.Covered}/{x.Total}")) + (b.Count > MaxPartialBranches ? $", ... ({b.Count - MaxPartialBranches} more)" : "");

    private static string Names(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(MaxListedNames)) + (names.Count > MaxListedNames ? $", ... ({names.Count - MaxListedNames} more)" : "");

    /// <summary>A very fragmented file can have hundreds of ranges; the first ones are enough to start with.</summary>
    private static string Capped(string ranges)
    {
        var parts = ranges.Split(", ");
        return parts.Length <= MaxRanges ? ranges : string.Join(", ", parts.Take(MaxRanges)) + $", ... ({parts.Length - MaxRanges} more range(s))";
    }
}
