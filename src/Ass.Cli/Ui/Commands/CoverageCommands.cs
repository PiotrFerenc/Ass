using System.Globalization;
using Ass.Application.Abstractions;
using Ass.Application.Features.Build;
using Ass.Application.Features.Coverage;
using Ass.Cli.Adapters;
using Ass.Domain.Common;
using Spectre.Console;

namespace Ass.Cli.Ui.Commands;

/// <summary>
/// /coverage: the user's own view of test coverage, without a model call. It sends the queries of the agent's coverage tools
/// (<c>coverage_run</c>, <c>coverage_report</c>, <c>coverage_diff</c>) and lays their result objects out for a terminal: the same
/// facts and the same warnings about a failing test run and about files changed since the measurement, in aligned, coloured columns.
/// </summary>
internal sealed class CoverageCommand : ISlashCommand, ISubcommandCompletion
{
    public const string CommandName = "coverage";

    /// <summary>A percentage at or above this is shown as good, one below <see cref="LowPercent"/> as bad, anything between as a warning.</summary>
    internal const int GoodPercent = 80;
    internal const int LowPercent = 50;

    /// <summary>Narrowest line the tables are cut to: below this a terminal wraps anyway and a cut path says nothing.</summary>
    internal const int MinWidth = 40;
    private const int MaxFailures = 10, MaxDiagnostics = 10, MaxTailLines = 15, MaxDiffFiles = 60, MaxNames = 8, MaxPartialBranches = 20, MaxRanges = 60;

    // Error codes of the coverage handlers this command words for a user. The handlers' own messages are written for the model
    // ("Call coverage_run first"), so the known ones are said again in terms of this command.
    private const string NoResult = "coverage.no_result", NotMeasured = "coverage.not_measured", NotAFile = "coverage.not_a_file",
        NoCheckpoint = "coverage.no_checkpoint", UnsupportedCollector = "coverage.unsupported_collector";

    private const string Changed = "changed since measured", Missing = "deleted or moved since measured";

    public string Name => CommandName;
    public string Description => "Show test coverage: the last measurement, a file, uncovered members, changed lines; or measure now";
    public string Usage => "/coverage [run [project]|file <path>|gaps [path]|diff [base]]";

    public IReadOnlyList<(string Name, string Hint)> Subcommands { get; } =
    [
        ("run", "run the tests with coverage now: /coverage run [project]"),
        ("file", "uncovered lines and partial branches of one file: /coverage file <path>"),
        ("gaps", "uncovered members: /coverage gaps [path]"),
        ("diff", "coverage of changed lines: /coverage diff [checkpoint|<ref>]"),
    ];

    public async Task ExecuteAsync(IReadOnlyList<string> args, SlashContext ctx)
    {
        if (ctx.Services.Coverage is not { } coverage) { ctx.Say("Coverage is not available.", ctx.Theme.Warning); return; }
        var sub = args.Count == 0 ? "" : args[0].ToLowerInvariant();
        var arg = args.Count > 1 ? args[1] : null;
        var view = new View(ctx);
        var ct = ctx.CancellationToken;
        switch (sub)
        {
            case "" :
            {
                var r = await coverage.ReportAsync(null, CoverageReportMode.Summary, ct);
                if (r.IsFailure) { await FailAsync(ctx, coverage, r.Error!, null); return; }
                view.Header(r.Value.Run);
                view.Summary(r.Value.Summary!);
                if (r.Value.Summary!.Files > 0)
                    ctx.Say("/coverage file <path> shows the uncovered lines, /coverage gaps [path] the members, /coverage diff the changed lines.", ctx.Theme.Dim);
                break;
            }
            case "run" when args.Count <= 2:
                await RunAsync(ctx, coverage, view, arg);
                break;
            case "file" when args.Count == 2:
            {
                var r = await coverage.ReportAsync(arg, CoverageReportMode.File, ct);
                if (r.IsFailure) { await FailAsync(ctx, coverage, r.Error!, arg); return; }
                view.Header(r.Value.Run);
                view.File(r.Value.File!);
                break;
            }
            case "gaps" when args.Count <= 2:
            {
                var r = await coverage.ReportAsync(arg, CoverageReportMode.Gaps, ct);
                if (r.IsFailure) { await FailAsync(ctx, coverage, r.Error!, arg); return; }
                view.Header(r.Value.Run);
                view.Gaps(r.Value.Scope, r.Value.Gaps!);
                break;
            }
            case "diff" when args.Count <= 2:
            {
                var r = await coverage.DiffAsync(arg, ct);
                if (r.IsFailure) { await FailAsync(ctx, coverage, r.Error!, arg); return; }
                view.Header(r.Value.Run);
                view.Diff(r.Value);
                break;
            }
            case "file":
                ctx.Say("Usage: /coverage file <path> (one measured source file; quote a path with spaces).", ctx.Theme.Warning);
                break;
            case "run" or "gaps" or "diff":
                ctx.Say("Usage: " + Usage + " (quote a path with spaces).", ctx.Theme.Warning);
                break;
            default:
                ctx.Say($"Unknown subcommand '{args[0]}'. Usage: {Usage}", ctx.Theme.Warning);
                break;
        }
    }

    private static async Task RunAsync(SlashContext ctx, ICoverageOperations coverage, View view, string? project)
    {
        var ct = ctx.CancellationToken;
        // Without a collector the run would build and test everything only to find no report: say what is missing before, not after.
        if (!await coverage.HasCollectorAsync(ct)) { NoCollector(ctx); return; }
        ctx.Say($"Running tests with coverage{ctx.Theme.Ellipsis} (slower than a plain test run; Ctrl+C cancels)", ctx.Theme.Dim);
        Result<CoverageRunReport> result;
        try
        {
            result = await coverage.RunAsync(project, ct);
        }
        catch (OperationCanceledException)
        {
            // The handler stores a result only as its last step, and removes the collector's raw output on every way out.
            ctx.Say("Coverage run cancelled. The stored result, if any, is unchanged.", ctx.Theme.Dim);
            return;
        }
        if (result.IsFailure)
        {
            if (ct.IsCancellationRequested) ctx.Say("Coverage run cancelled. The stored result, if any, is unchanged.", ctx.Theme.Dim);
            else await FailAsync(ctx, coverage, result.Error!, project);
            return;
        }
        var r = result.Value;
        // The test outcome first: the numbers of a failing run must never be read as those of a passing one.
        view.Tests(r.Tests);
        if (r.Coverage is not { } summary)
        {
            ctx.Say(ForUser(r.Note ?? "No coverage was collected."), ctx.Theme.Warning);
            return;
        }
        if (!r.Tests.Succeeded)
            ctx.Say(r.Tests.TimedOut ? "The test run timed out: the coverage below is PARTIAL." : "The tests FAILED: the coverage below is that of a failing run.", ctx.Theme.Error);
        ctx.Say($"Coverage stored ({r.Reports} report(s) merged, {summary.Run.Collector}{View.Scope(summary.Run)}).", ctx.Theme.Dim);
        view.Summary(summary);
    }

    private static void NoCollector(SlashContext ctx)
    {
        ctx.Say("No coverage collector is referenced in this workspace, so coverage cannot be measured.", ctx.Theme.Warning);
        ctx.Say($"Add the {CoverageCollectors.CoverletPackage} package to the test project (dotnet add <test project> package {CoverageCollectors.CoverletPackage}), then run /coverage run.", ctx.Theme.Dim);
    }

    private static async Task FailAsync(SlashContext ctx, ICoverageOperations coverage, Error error, string? arg)
    {
        switch (error.Code)
        {
            case NoResult:
                // Nothing stored: either nobody measured yet, or nothing here can be measured. The second needs a different advice.
                if (!await coverage.HasCollectorAsync(ctx.CancellationToken)) { NoCollector(ctx); return; }
                ctx.Say("No coverage has been measured in this workspace yet.", ctx.Theme.Dim);
                ctx.Say("Run /coverage run [project] to measure: it runs the tests with the coverage collector and stores the result.", ctx.Theme.Dim);
                break;
            case NotMeasured:
                ctx.Say($"The stored coverage result has no source file at or under '{arg}'. It only knows code that a measured test run loaded: no test projects, no generated code, no files without executable lines. /coverage shows what was measured.", ctx.Theme.Warning);
                break;
            case NotAFile:
                ctx.Say($"'{arg}' is not one measured source file. Use /coverage gaps {arg} for a directory or a project.", ctx.Theme.Warning);
                break;
            case NoCheckpoint:
                ctx.Say("There is no checkpoint yet (one is taken before the first change of a turn). Use /coverage diff for the uncommitted changes.", ctx.Theme.Warning);
                break;
            case UnsupportedCollector:
                ctx.Say($"The test projects use {CoverageCollectors.TestingPlatformPackage} (Microsoft.Testing.Platform), which this command cannot drive. Reference the {CoverageCollectors.CoverletPackage} package in the test projects instead.", ctx.Theme.Warning);
                break;
            default:
                ctx.Say(ForUser(error.Message), ctx.Theme.Error);
                break;
        }
    }

    /// <summary>A handler's text in the user's terms: its advice names the agent's tools, the user has this command.</summary>
    internal static string ForUser(string message) => message
        .Replace("Call coverage_run", "Run /coverage run", StringComparison.Ordinal)
        .Replace("run coverage_run", "run /coverage run", StringComparison.Ordinal)
        .Replace("Run coverage_run", "Run /coverage run", StringComparison.Ordinal)
        .Replace("coverage_run", "/coverage run", StringComparison.Ordinal)
        .Replace(" (nuget_add)", "", StringComparison.Ordinal);

    /// <summary>Lays coverage results out on the console. Table rows are cut to the terminal width; prose and line ranges wrap instead, so no fact is lost.</summary>
    private sealed class View(SlashContext ctx)
    {
        private readonly Theme _t = ctx.Theme;

        /// <summary>
        /// The width rows are cut to, or null for output that is not a terminal (a pipe, a file): there nothing is cut, because the
        /// reported width is a default and not a fact, and a cut line cannot be scrolled back to.
        /// </summary>
        private int? Width => ctx.Console.Profile.Capabilities.Interactive ? Math.Max(MinWidth, ctx.Console.Profile.Width - 1) : null;

        public static string Scope(CoverageRunInfo run) =>
            (run.Project is null ? "" : $"; only project {run.Project}") + (run.Filter is null ? "" : $"; only tests matching '{run.Filter}'");

        private Style PercentStyle(int covered, int total)
        {
            if (total <= 0) return _t.Dim;
            var percent = 100.0 * covered / total;
            return percent >= GoodPercent ? _t.Success : percent >= LowPercent ? _t.Warning : _t.Error;
        }

        private static string Ratio(int covered, int total) => $"({covered}/{total})";

        /// <summary>One line of several styled parts, not cut.</summary>
        private void Write(params ReadOnlySpan<(string Text, Style Style)> parts)
        {
            foreach (var (text, style) in parts)
                if (text.Length > 0) ctx.Console.Write(new Text(text, style));
            ctx.Console.WriteLine();
        }

        /// <summary>One table row: cut at the terminal width with an ellipsis, so a row never wraps into the next one.</summary>
        private void Row(params ReadOnlySpan<(string Text, Style Style)> parts)
        {
            var left = Width ?? int.MaxValue;
            foreach (var (text, style) in parts)
            {
                if (left <= 0) break;
                var shown = text.Length <= left ? text : CutRight(text, left);
                if (shown.Length > 0) ctx.Console.Write(new Text(shown, style));
                left = text.Length <= left ? left - text.Length : 0;
            }
            ctx.Console.WriteLine();
        }

        private string CutRight(string s, int max)
        {
            if (s.Length <= max) return s;
            var dots = _t.Ellipsis;
            return max <= dots.Length ? s[..Math.Max(0, max)] : s[..(max - dots.Length)] + dots;
        }

        /// <summary>A path cut at its start: the file name at the end is the part that tells files apart.</summary>
        private string CutLeft(string s, int max)
        {
            if (s.Length <= max) return s;
            var dots = _t.Ellipsis;
            return max <= dots.Length ? s[^Math.Max(0, max)..] : dots + s[^(max - dots.Length)..];
        }

        /// <summary>The width a column of paths gets: its longest entry, or what the terminal leaves beside <paramref name="fixedWidth"/>.</summary>
        private int PathWidth(IEnumerable<string> paths, int fixedWidth, int min = 12)
        {
            var longest = paths.Select(p => p.Length).DefaultIfEmpty(0).Max();
            return Width is { } w ? Math.Min(longest, Math.Max(min, w - fixedWidth)) : longest;
        }

        private static string StateText(SourceState state) => state == SourceState.Missing ? Missing : Changed;

        // ---- measurement and test outcome ----

        /// <summary>When and how the shown numbers were measured, and how the test run ended. A failing run is named before anything else.</summary>
        public void Header(CoverageRunInfo run)
        {
            var t = run.Tests;
            if (t.TimedOut) ctx.Say("The test run of this measurement TIMED OUT: the numbers below are partial.", _t.Error);
            else if (!t.Succeeded) ctx.Say($"The tests of this measurement FAILED ({t.Failed} failed of {t.Total}): the numbers below are those of a failing run.", _t.Error);
            Write(("Coverage", _t.Heading),
                ($"  measured {CoverageAnalysis.Age(run.Age)} ({run.MeasuredAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC, {run.Collector}{Scope(run)})", _t.Dim),
                (t.Succeeded && !t.TimedOut ? $"  tests passed ({t.Passed})" : "", _t.Success));
        }

        /// <summary>The outcome of the test run just made, in the order of importance: timeout, broken build, failures, success.</summary>
        public void Tests(TestReport r)
        {
            var t = r.Tests;
            if (r.TimedOut) ctx.Say($"{_t.Cross} Test run timed out and was killed.", _t.Error);
            else if (r.BuildFailed)
            {
                ctx.Say($"{_t.Cross} Build FAILED, tests did not run: {r.Build.ErrorCount} error(s), {r.Build.WarningCount} warning(s).", _t.Error);
                var errors = r.Build.Diagnostics.Where(d => d.Severity == BuildSeverity.Error).ToList();
                foreach (var d in errors.Take(MaxDiagnostics))
                    ctx.Say($"  {(d.Path is null ? "" : d.Path + (d.Line is { } l ? $"({l},{d.Column ?? 1})" : "") + ": ")}error {d.Code}: {d.Message}");
                if (errors.Count > MaxDiagnostics) ctx.Say($"  {_t.Ellipsis} {errors.Count - MaxDiagnostics} more error(s)", _t.Dim);
            }
            else if (r.Succeeded)
                ctx.Say(t.SummaryFound ? $"{_t.Check} All tests passed: passed {t.Passed}, failed 0, skipped {t.Skipped}, total {t.Total}." : $"{_t.Check} Tests succeeded (no summary line found).", _t.Success);
            else
                ctx.Say($"{_t.Cross} Tests FAILED (exit code {r.ExitCode}): failed {t.Failed}, passed {t.Passed}, skipped {t.Skipped}, total {t.Total}.", _t.Error);

            foreach (var f in t.Failures.Take(MaxFailures))
            {
                Write(("  FAILED ", _t.Error), (f.Name, _t.Plain), (f.Path is null ? "" : $"  at {f.Path}{(f.Line is { } l ? ":" + l : "")}", _t.Dim));
                if (FirstLine(f.Message) is { } message) ctx.Say("    " + message, _t.Dim);
            }
            var hidden = Math.Max(0, t.Failures.Count - MaxFailures) + t.OmittedFailures;
            if (hidden > 0) ctx.Say($"  {_t.Ellipsis} {hidden} more failed test(s)", _t.Dim);

            if (r.RawTail is { } tail && !r.Succeeded)
            {
                ctx.Say("  End of the test output:", _t.Dim);
                foreach (var line in tail.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').TakeLast(MaxTailLines)) ctx.Say("  " + line, _t.Dim);
            }
        }

        private static string? FirstLine(string? message) =>
            message?.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);

        // ---- summary ----

        public void Summary(CoverageSummary s)
        {
            if (s.Scope is not null) ctx.Say($"Scope: {s.Scope}", _t.Dim);
            if (s.Files == 0)
            {
                ctx.Say("No source file of the workspace was measured (only test code or generated code was loaded).", _t.Warning);
                return;
            }
            var total = s.Total;
            Write(("Total     ", _t.Heading),
                ("lines ", _t.Plain), (CoverageCount.Percent(total.CoveredLines, total.Lines), PercentStyle(total.CoveredLines, total.Lines)), (" " + Ratio(total.CoveredLines, total.Lines), _t.Dim),
                ("   branches ", _t.Plain), (CoverageCount.Percent(total.CoveredBranches, total.Branches), PercentStyle(total.CoveredBranches, total.Branches)), (" " + Ratio(total.CoveredBranches, total.Branches), _t.Dim),
                ($"   {s.Files} file(s)", _t.Dim));
            if (s.ChangedFiles > 0)
                ctx.Say($"{s.ChangedFiles} of these file(s) {Changed}: their numbers describe the old content. Run /coverage run again.", _t.Warning);

            if (s.Projects.Count > 1 || (s.Projects.Count == 1 && s.Projects[0].Project.Length > 0)) Projects(s.Projects);

            if (s.TopFiles.Count == 0) { ctx.Say("Every measured line is covered.", _t.Success); return; }
            TopFiles(s.TopFiles);
            if (s.OmittedFiles > 0) ctx.Say($"  {_t.Ellipsis} {s.OmittedFiles} more file(s) with uncovered lines", _t.Dim);
        }

        private void Projects(IReadOnlyList<ProjectCoverage> projects)
        {
            static string NameOf(ProjectCoverage p) => p.Project.Length == 0 ? "(no project)" : p.Project;
            var lineRatios = projects.Select(p => Ratio(p.Count.CoveredLines, p.Count.Lines)).ToList();
            var branchRatios = projects.Select(p => Ratio(p.Count.CoveredBranches, p.Count.Branches)).ToList();
            // A percentage is at most "100.0%"; a ratio column is as wide as its widest entry (or its title).
            const int pct = 6;
            var lw = Math.Max(lineRatios.Max(x => x.Length), "lines".Length);
            var bw = Math.Max(branchRatios.Max(x => x.Length), "branches".Length - pct);
            var fixedWidth = 2 + 2 + pct + 1 + lw + 2 + pct + 1 + bw + 2 + 5;
            var nw = Math.Max("project".Length, PathWidth(projects.Select(NameOf), fixedWidth));

            Row(("  " + "project".PadRight(nw) + "  " + "lines".PadLeft(pct).PadRight(pct + 1 + lw) + "  " + "branches".PadRight(pct + 1 + bw) + "  " + "files".PadLeft(5), _t.Dim));
            for (var i = 0; i < projects.Count; i++)
            {
                var c = projects[i].Count;
                Row(("  " + CutLeft(NameOf(projects[i]), nw).PadRight(nw) + "  ", _t.Plain),
                    (CoverageCount.Percent(c.CoveredLines, c.Lines).PadLeft(pct), PercentStyle(c.CoveredLines, c.Lines)), (" " + lineRatios[i].PadRight(lw) + "  ", _t.Dim),
                    (CoverageCount.Percent(c.CoveredBranches, c.Branches).PadLeft(pct), PercentStyle(c.CoveredBranches, c.Branches)), (" " + branchRatios[i].PadRight(bw) + "  ", _t.Dim),
                    (projects[i].Files.ToString(CultureInfo.InvariantCulture).PadLeft(5), _t.Plain));
            }
        }

        private void TopFiles(IReadOnlyList<FileCoverage> files)
        {
            const string title = "uncovered";
            const int pct = 6;
            var fixedWidth = 2 + title.Length + 2 + pct + 2;
            ctx.Say("Most uncovered lines", _t.Heading);
            Row(("  " + title + "  " + "lines".PadLeft(pct) + "  file", _t.Dim));
            foreach (var f in files)
            {
                // The mark of a stale file is kept whole: its numbers describe other content than the file has now.
                var mark = f.State == SourceState.Unchanged ? "" : $"  [{StateText(f.State)}]";
                var pw = Width is { } w ? Math.Max(12, w - fixedWidth - mark.Length) : int.MaxValue;
                Row(("  " + f.Count.UncoveredLines.ToString(CultureInfo.InvariantCulture).PadLeft(title.Length) + "  ", _t.Plain),
                    (CoverageCount.Percent(f.Count.CoveredLines, f.Count.Lines).PadLeft(pct), PercentStyle(f.Count.CoveredLines, f.Count.Lines)),
                    ("  " + CutLeft(f.Path, pw), _t.Plain), (mark, _t.Warning));
            }
        }

        // ---- one file ----

        public void File(CoverageFileDetail f)
        {
            Write((f.Path, _t.Accent), (f.Project.Length == 0 ? "" : $"  ({f.Project})", _t.Dim));
            var c = f.Count;
            void Numbers(string lead) =>
                Write((lead, _t.Plain), ("lines ", _t.Plain), (CoverageCount.Percent(c.CoveredLines, c.Lines), PercentStyle(c.CoveredLines, c.Lines)), (" " + Ratio(c.CoveredLines, c.Lines), _t.Dim),
                    ("   branches ", _t.Plain), (CoverageCount.Percent(c.CoveredBranches, c.Branches), PercentStyle(c.CoveredBranches, c.Branches)), (" " + Ratio(c.CoveredBranches, c.Branches), _t.Dim));

            if (f.State != SourceState.Unchanged)
            {
                // No ranges: after an edit the measured line numbers point at other code.
                ctx.Say($"  This file was {StateText(f.State)}: its line numbers no longer fit. Run /coverage run again.", _t.Warning);
                Numbers("  At the measurement: ");
                return;
            }
            Numbers("  ");
            if (f.UncoveredRanges.Length == 0) ctx.Say("  Uncovered lines: none", _t.Success);
            else ctx.Say("  Uncovered lines: " + Capped(f.UncoveredRanges));
            if (f.PartialBranches.Count > 0) ctx.Say("  Partially covered branches (line: taken/total): " + Branches(f.PartialBranches));
        }

        private string Branches(IReadOnlyList<PartialBranch> b) =>
            string.Join(", ", b.Take(MaxPartialBranches).Select(x => $"{x.Line}: {x.Covered}/{x.Total}")) + (b.Count > MaxPartialBranches ? $", {_t.Ellipsis} ({b.Count - MaxPartialBranches} more)" : "");

        /// <summary>A very fragmented file can have hundreds of ranges; the first ones are enough to start with.</summary>
        private string Capped(string ranges)
        {
            var parts = ranges.Split(", ");
            return parts.Length <= MaxRanges ? ranges : string.Join(", ", parts.Take(MaxRanges)) + $", {_t.Ellipsis} ({parts.Length - MaxRanges} more range(s))";
        }

        private string Names(IReadOnlyList<string> names) =>
            string.Join(", ", names.Take(MaxNames)) + (names.Count > MaxNames ? $", {_t.Ellipsis} ({names.Count - MaxNames} more)" : "");

        // ---- uncovered members ----

        public void Gaps(string? scope, CoverageGapsDetail g)
        {
            if (scope is not null) ctx.Say($"Scope: {scope}", _t.Dim);
            if (g.Gaps.Count == 0)
            {
                if (g.FilesExamined == 0 && g.ChangedFiles.Count > 0) ctx.Say($"No gaps can be listed: every file with uncovered lines {Changed}.", _t.Warning);
                else ctx.Say("No uncovered or partially covered member found.", _t.Success);
            }
            else
            {
                var rows = g.Gaps.Select(x => (
                    What: x.UncoveredLines == 0 ? $"{x.PartialBranches} partial"
                        : x.UncoveredLines == x.Lines ? $"{x.UncoveredLines}/{x.Lines} never run"
                        : $"{x.UncoveredLines}/{x.Lines}" + (x.PartialBranches > 0 ? $" +{x.PartialBranches} partial" : ""),
                    Name: x.Kind == "Type" ? x.Name + " (initializers, primary constructor)" : x.Name,
                    Location: $"{x.Path}:{x.StartLine}-{x.EndLine}",
                    Style: x.UncoveredLines == x.Lines && x.Lines > 0 ? _t.Error : _t.Warning)).ToList();
                const string title = "uncovered/lines";
                var ww = Math.Max(title.Length, rows.Max(r => r.What.Length));
                var longestName = rows.Max(r => r.Name.Length);
                var longestLocation = rows.Max(r => r.Location.Length);
                var (nw, lw) = (longestName, longestLocation);
                if (Width is { } w && 2 + ww + 2 + nw + 2 + lw > w)
                {
                    // Too narrow for both: the member keeps what the location can spare, but each gets at least a readable piece.
                    var rest = Math.Max(24, w - (2 + ww + 2 + 2));
                    nw = Math.Min(longestName, Math.Max(12, rest - Math.Min(longestLocation, rest / 2)));
                    lw = Math.Max(12, rest - nw);
                }
                ctx.Say("Uncovered members", _t.Heading);
                Row(("  " + title.PadRight(ww) + "  " + "member".PadRight(nw) + "  location", _t.Dim));
                foreach (var r in rows)
                    Row(("  " + r.What.PadRight(ww), r.Style), ("  " + CutRight(r.Name, nw).PadRight(nw), _t.Plain), ("  " + CutLeft(r.Location, lw), _t.Dim));
                if (rows.Any(r => r.What.Contains("partial", StringComparison.Ordinal))) ctx.Say("  partial = lines whose branch conditions were only partly taken", _t.Dim);
                if (g.Omitted > 0) ctx.Say($"  {_t.Ellipsis} {g.Omitted} more member(s); narrow with /coverage gaps <path>", _t.Dim);
            }
            if (g.FilesNotExamined > 0) ctx.Say($"{g.FilesNotExamined} more file(s) with uncovered lines not examined; narrow with /coverage gaps <path>.", _t.Dim);
            if (g.ChangedFiles.Count > 0) ctx.Say($"Skipped, {Changed}; run /coverage run again ({g.ChangedFiles.Count}): {Names(g.ChangedFiles)}", _t.Warning);
            if (g.UnreadableFiles.Count > 0) ctx.Say($"Skipped, no outline available ({g.UnreadableFiles.Count}): {Names(g.UnreadableFiles)}", _t.Dim);
        }

        // ---- changed lines ----

        public void Diff(CoverageDiffReport r)
        {
            ctx.Say($"Changes since {r.Base}", _t.Heading);
            var fresh = r.Files.Count(f => f.State == SourceState.Unchanged);
            if (r.Files.Count == 0)
                ctx.Say(r.NotMeasured.Count == 0 ? "No changed C# source lines." : "No changed line lies in measured code.", _t.Dim);
            else if (fresh == 0)
                ctx.Say($"The measurement predates these changes: all {r.StaleFiles} changed measured file(s) were modified after it, so there is no meaningful number. Run /coverage run, then /coverage diff again.", _t.Warning);
            else
            {
                if (r.Coverable == 0) ctx.Say("None of the changed lines is coverable (declarations, comments, blank lines).", _t.Dim);
                else
                    Write(($"{r.Covered} of {r.Coverable} changed coverable lines covered  ", _t.Plain), (CoverageCount.Percent(r.Covered, r.Coverable), PercentStyle(r.Covered, r.Coverable)));
                if (r.StaleFiles > 0)
                    ctx.Say($"NOT in this total: {r.StaleFiles} file(s) {Changed}. Run /coverage run again to include them.", _t.Warning);
            }

            var shown = r.Files.Take(MaxDiffFiles).ToList();
            var cells = shown.Select(f => f.State != SourceState.Unchanged ? "stale" : f.Coverable == 0 ? "-" : $"{f.Covered}/{f.Coverable}").ToList();
            var cw = cells.Count == 0 ? 0 : Math.Max("covered".Length, cells.Max(c => c.Length));
            if (shown.Count > 0) Row(("  " + "covered".PadRight(cw) + "  file", _t.Dim));
            for (var i = 0; i < shown.Count; i++)
            {
                var f = shown[i];
                var pw = Width is { } w ? Math.Max(12, w - 2 - cw - 2) : int.MaxValue;
                var style = f.State != SourceState.Unchanged ? _t.Warning : f.Coverable == 0 ? _t.Dim : PercentStyle(f.Covered, f.Coverable);
                Row(("  " + cells[i].PadRight(cw), style), ("  " + CutLeft(f.Path, pw), _t.Plain));
                // The details wrap instead of being cut: the uncovered lines are what this command is asked for.
                var indent = new string(' ', 2 + cw + 2);
                if (f.State != SourceState.Unchanged) ctx.Say($"{indent}{StateText(f.State)}; run /coverage run again", _t.Warning);
                else if (f.Coverable == 0) ctx.Say($"{indent}{f.ChangedLines} changed line(s), none coverable", _t.Dim);
                else
                {
                    if (f.UncoveredRanges.Length > 0) ctx.Say($"{indent}uncovered lines: {Capped(f.UncoveredRanges)}");
                    if (f.PartialBranches.Count > 0) ctx.Say($"{indent}partially covered branches (line: taken/total): {Branches(f.PartialBranches)}");
                }
            }
            if (r.Files.Count > MaxDiffFiles) ctx.Say($"  {_t.Ellipsis} {r.Files.Count - MaxDiffFiles} more changed file(s)", _t.Dim);
            if (r.NotMeasured.Count > 0)
                ctx.Say($"Not in the coverage data ({r.NotMeasured.Count}; test code, files without executable lines, or code no measured test loaded): {Names(r.NotMeasured)}", _t.Dim);
            if (r.Ignored > 0) ctx.Say($"Ignored: {r.Ignored} generated file(s).", _t.Dim);
        }
    }
}
