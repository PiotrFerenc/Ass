using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
using Ass.Application.Features.Build;
using Ass.Application.Features.Coverage;
using Ass.Application.Models;
using Ass.Cli.Adapters;
using Ass.Cli.Tests.App;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Spectre.Console.Testing;

namespace Ass.Cli.Tests.Ui;

public class CoverageCommandTests
{
    private sealed class NoSession : ISessionControl, ISessionCatalog, IUndoAction
    {
        public AgentMode Mode => AgentMode.Plan;
        public string Model => "m";
        public IReadOnlyList<TodoItem> Todos => [];
        public Task SetModeAsync(AgentMode mode, CancellationToken ct) => Task.CompletedTask;
        public Task<ModelChangeResult> SetModelAsync(string model, CancellationToken ct) => Task.FromResult(new ModelChangeResult(true));
        public Task ClearAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<string> CompactAsync(CancellationToken ct) => Task.FromResult("c");
        public Task<bool> ResumeAsync(string sessionId, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<SessionSummary>>([]);
        public Task<UndoResult> UndoAsync(CancellationToken ct) => Task.FromResult(new UndoResult(true, "u"));
    }

    /// <summary>Answers with prepared results and records what was asked.</summary>
    private sealed class CoverageFake : ICoverageOperations
    {
        public bool Collector { get; set; } = true;
        public Result<CoverageReport> Report { get; set; } = Result<CoverageReport>.Fail("coverage.no_result", "No coverage has been measured in this workspace yet. Call coverage_run first.");
        public Result<CoverageDiffReport> Diff { get; set; } = Result<CoverageDiffReport>.Fail("coverage.no_result", "No coverage has been measured in this workspace yet. Call coverage_run first.");
        public Func<CancellationToken, Task<Result<CoverageRunReport>>> Run { get; set; } = _ => throw new InvalidOperationException("no run expected");
        public List<string> Calls { get; } = [];

        public Task<bool> HasCollectorAsync(CancellationToken ct) => Task.FromResult(Collector);
        public Task<Result<CoverageRunReport>> RunAsync(string? project, CancellationToken ct) { Calls.Add($"run:{project}"); return Run(ct); }
        public Task<Result<CoverageReport>> ReportAsync(string? path, CoverageReportMode mode, CancellationToken ct) { Calls.Add($"report:{mode}:{path}"); return Task.FromResult(Report); }
        public Task<Result<CoverageDiffReport>> DiffAsync(string? @base, CancellationToken ct) { Calls.Add($"diff:{@base}"); return Task.FromResult(Diff); }
    }

    private sealed record Sut(SlashCommandRegistry Registry, SlashContext Ctx, TestConsole Console, CoverageFake Coverage)
    {
        public async Task<string> Run(string line)
        {
            Assert.True(await Registry.TryExecuteAsync(line, Ctx));
            return Console.Output.ReplaceLineEndings("\n");
        }
    }

    private static Sut Make(CoverageFake? coverage = null, bool interactive = true, int width = 200, CancellationToken ct = default)
    {
        coverage ??= new CoverageFake();
        var c = T.Console(interactive, width);
        var s = new NoSession();
        var r = SlashCommandRegistry.CreateDefault();
        return new Sut(r, new SlashContext(c, T.Theme(c), s, s, s, r, ct, new SlashServices { Coverage = coverage }), c, coverage);
    }

    // ---- sample results ----

    private static readonly CoverageTestOutcome Passed = new(true, false, 12, 0, 0, 12);
    private static readonly CoverageTestOutcome Failed = new(false, false, 10, 2, 0, 12);

    private static CoverageRunInfo Info(CoverageTestOutcome? tests = null, string? project = null) =>
        new(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero), TimeSpan.FromMinutes(3), project, null, "coverlet", tests ?? Passed);

    private static CoverageSummary Summary(CoverageTestOutcome? tests = null, SourceState second = SourceState.Unchanged, string longPath = "src/Shop/Orders/OrderService.cs") =>
        new(Info(tests), null, 14, new CoverageCount(301, 401, 30, 50),
            [new ProjectCoverage("src/Shop/Shop.csproj", 10, new CoverageCount(280, 300, 28, 40)), new ProjectCoverage("src/Shop.Data/Shop.Data.csproj", 4, new CoverageCount(21, 101, 2, 10))],
            [new FileCoverage("src/Shop.Data/Repository.cs", new CoverageCount(14, 80, 0, 6), SourceState.Unchanged), new FileCoverage(longPath, new CoverageCount(60, 80, 4, 8), second)],
            3, second == SourceState.Unchanged ? 0 : 1);

    private static Result<CoverageReport> SummaryReport(CoverageSummary s) => new CoverageReport(s.Run, null, s, null, null);

    private static TestReport Tests(bool succeeded, params TestFailure[] failures) =>
        new(succeeded, succeeded ? 0 : 1, false, false, new TestRunReport(true, 12 - failures.Length, failures.Length, 0, 12, failures, 0), new MSBuildReport([], 0, 0, 0), null);

    private static IEnumerable<string> Lines(string output) => output.Split('\n');

    // ---- /coverage ----

    [Fact]
    public async Task Shows_the_stored_summary_with_its_age_test_outcome_projects_and_worst_files()
    {
        var sut = Make(new CoverageFake { Report = SummaryReport(Summary()) });

        var o = await sut.Run("/coverage");

        Assert.Equal(["report:Summary:"], sut.Coverage.Calls);
        Assert.Contains("Coverage  measured 3 minutes ago (2026-12-21 10:00 UTC, coverlet)  tests passed (12)", o);
        Assert.Contains("Total     lines 75.0% (301/401)   branches 60.0% (30/50)   14 file(s)", o);
        Assert.Contains("  src/Shop/Shop.csproj             93.3% (280/300)   70.0% (28/40)     10", o);
        Assert.Contains("  src/Shop.Data/Shop.Data.csproj   20.7% (21/101)    20.0% (2/10)       4", o);
        Assert.Contains("Most uncovered lines", o);
        Assert.Contains("         66   17.5%  src/Shop.Data/Repository.cs", o);
        Assert.Contains("         20   75.0%  src/Shop/Orders/OrderService.cs", o);
        Assert.Contains("3 more file(s) with uncovered lines", o);
        Assert.Contains("/coverage file <path>", o);
        Assert.DoesNotContain("FAILED", o);
        Assert.DoesNotContain("changed since measured", o);
        Assert.DoesNotContain("coverage_run", o);
    }

    [Fact]
    public async Task Without_a_stored_result_it_says_so_and_how_to_measure()
    {
        var sut = Make();

        var o = await sut.Run("/coverage");

        Assert.Contains("No coverage has been measured in this workspace yet.", o);
        Assert.Contains("/coverage run [project]", o);
        Assert.DoesNotContain("coverage_run", o);       // the handler's advice names the agent's tool; the user has the command
        Assert.DoesNotContain("coverlet.collector", o);
    }

    [Theory]
    [InlineData("/coverage")]
    [InlineData("/coverage run")]
    [InlineData("/coverage gaps")]
    [InlineData("/coverage diff")]
    [InlineData("/coverage file a.cs")]
    public async Task Without_a_collector_it_says_what_to_add_and_never_starts_a_run(string line)
    {
        var sut = Make(new CoverageFake { Collector = false });

        var o = await sut.Run(line);

        Assert.Contains("No coverage collector is referenced in this workspace", o);
        Assert.Contains("coverlet.collector", o);
        Assert.Contains("dotnet add <test project> package coverlet.collector", o);
        Assert.DoesNotContain(sut.Coverage.Calls, c => c.StartsWith("run:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_stored_result_is_shown_even_when_the_collector_is_no_longer_referenced()
    {
        var sut = Make(new CoverageFake { Collector = false, Report = SummaryReport(Summary()) });

        Assert.Contains("Total     lines 75.0%", await sut.Run("/coverage"));
    }

    [Fact]
    public async Task A_file_changed_since_the_measurement_is_marked_and_the_summary_warns()
    {
        var sut = Make(new CoverageFake { Report = SummaryReport(Summary(second: SourceState.Changed)) });

        var o = await sut.Run("/coverage");

        Assert.Contains("1 of these file(s) changed since measured: their numbers describe the old content. Run /coverage run again.", o);
        Assert.Contains("src/Shop/Orders/OrderService.cs  [changed since measured]", o);
        Assert.DoesNotContain("Repository.cs  [", o);
    }

    [Fact]
    public async Task A_deleted_file_is_marked_as_such()
    {
        var sut = Make(new CoverageFake { Report = SummaryReport(Summary(second: SourceState.Missing)) });

        Assert.Contains("OrderService.cs  [deleted or moved since measured]", await sut.Run("/coverage"));
    }

    [Fact]
    public async Task A_measurement_of_failing_tests_is_named_as_failing_before_any_number()
    {
        var sut = Make(new CoverageFake { Report = SummaryReport(Summary(Failed)) });

        var o = await sut.Run("/coverage");

        Assert.StartsWith("The tests of this measurement FAILED (2 failed of 12)", o);
        Assert.DoesNotContain("tests passed", o);
        Assert.True(o.IndexOf("FAILED", StringComparison.Ordinal) < o.IndexOf("Total", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_measurement_of_a_timed_out_run_is_named_as_partial()
    {
        var sut = Make(new CoverageFake { Report = SummaryReport(Summary(new CoverageTestOutcome(false, true, 3, 0, 0, 3))) });

        var o = await sut.Run("/coverage");

        Assert.StartsWith("The test run of this measurement TIMED OUT: the numbers below are partial.", o);
        Assert.DoesNotContain("tests passed", o);
    }

    [Fact]
    public async Task A_measurement_without_source_files_says_so_and_full_coverage_too()
    {
        var empty = new CoverageSummary(Info(), null, 0, default, [], [], 0, 0);
        Assert.Contains("No source file of the workspace was measured", await Make(new CoverageFake { Report = SummaryReport(empty) }).Run("/coverage"));

        var full = new CoverageSummary(Info(), null, 1, new CoverageCount(5, 5, 0, 0), [new ProjectCoverage("", 1, new CoverageCount(5, 5, 0, 0))], [], 0, 0);
        var o = await Make(new CoverageFake { Report = SummaryReport(full) }).Run("/coverage");
        Assert.Contains("lines 100.0% (5/5)   branches n/a (0/0)", o);      // nothing to cover is never a made-up percentage
        Assert.Contains("Every measured line is covered.", o);
        Assert.DoesNotContain("project", o);                                // one unnamed project: no table
    }

    // ---- /coverage run ----

    [Fact]
    public async Task Run_announces_itself_measures_and_shows_the_test_outcome_before_the_summary()
    {
        var fake = new CoverageFake();
        fake.Run = _ => Task.FromResult<Result<CoverageRunReport>>(new CoverageRunReport(Tests(true), Summary() with { Run = Info(project: "tests/Shop.Tests") }, null, 2));
        var sut = Make(fake);

        var o = await sut.Run("/coverage run tests/Shop.Tests");

        Assert.Equal(["run:tests/Shop.Tests"], fake.Calls);
        var lines = Lines(o).ToList();
        Assert.StartsWith("Running tests with coverage", lines[0]);
        Assert.Contains("Ctrl+C cancels", lines[0]);
        Assert.Equal("v All tests passed: passed 12, failed 0, skipped 0, total 12.", lines[1]);
        Assert.Equal("Coverage stored (2 report(s) merged, coverlet; only project tests/Shop.Tests).", lines[2]);
        Assert.StartsWith("Total     lines 75.0% (301/401)", lines[3]);
        Assert.Contains("Most uncovered lines", o);
    }

    [Fact]
    public async Task Run_without_a_project_measures_everything()
    {
        var fake = new CoverageFake();
        fake.Run = _ => Task.FromResult<Result<CoverageRunReport>>(new CoverageRunReport(Tests(true), Summary(), null, 1));

        await Make(fake).Run("/coverage run");

        Assert.Equal(["run:"], fake.Calls);
    }

    [Fact]
    public async Task Run_with_failing_tests_shows_the_failure_first_and_never_as_success()
    {
        var fake = new CoverageFake();
        fake.Run = _ => Task.FromResult<Result<CoverageRunReport>>(new CoverageRunReport(
            Tests(false, new TestFailure("Shop.Tests.OrderTests.Total_is_summed", "Assert.Equal() Failure\nExpected: 3\nActual: 2", "tests/Shop.Tests/OrderTests.cs", 17)),
            Summary(new CoverageTestOutcome(false, false, 11, 1, 0, 12)), null, 1));

        var o = await Make(fake).Run("/coverage run");

        var lines = Lines(o).ToList();
        Assert.Equal("x Tests FAILED (exit code 1): failed 1, passed 11, skipped 0, total 12.", lines[1]);
        Assert.Equal("  FAILED Shop.Tests.OrderTests.Total_is_summed  at tests/Shop.Tests/OrderTests.cs:17", lines[2]);
        Assert.Equal("    Assert.Equal() Failure", lines[3]);
        Assert.Equal("The tests FAILED: the coverage below is that of a failing run.", lines[4]);
        Assert.StartsWith("Coverage stored", lines[5]);
        Assert.Contains("Total     lines 75.0%", o);
        Assert.DoesNotContain("passed:", o);
        Assert.DoesNotContain("All tests passed", o);
    }

    [Fact]
    public async Task Run_that_times_out_calls_the_coverage_partial()
    {
        var fake = new CoverageFake();
        fake.Run = _ => Task.FromResult<Result<CoverageRunReport>>(new CoverageRunReport(
            Tests(false) with { TimedOut = true }, Summary(new CoverageTestOutcome(false, true, 0, 0, 0, 0)), null, 1));

        var o = await Make(fake).Run("/coverage run");

        Assert.Contains("x Test run timed out and was killed.", o);
        Assert.Contains("The test run timed out: the coverage below is PARTIAL.", o);
    }

    [Fact]
    public async Task Run_with_a_broken_build_shows_the_errors_and_the_reason_there_is_no_coverage()
    {
        var fake = new CoverageFake();
        var build = new MSBuildReport([new BuildDiagnostic(BuildSeverity.Error, "CS1002", "; expected", "src/Shop/A.cs", 4, 9, null)], 1, 0, 0);
        fake.Run = _ => Task.FromResult<Result<CoverageRunReport>>(new CoverageRunReport(
            new TestReport(false, 1, false, true, new TestRunReport(false, 0, 0, 0, 0, [], 0), build, null),
            null, "No coverage was collected because the build failed. The previously stored coverage result, if any, is unchanged.", 0));

        var o = await Make(fake).Run("/coverage run");

        Assert.Contains("x Build FAILED, tests did not run: 1 error(s), 0 warning(s).", o);
        Assert.Contains("  src/Shop/A.cs(4,9): error CS1002: ; expected", o);
        Assert.Contains("No coverage was collected because the build failed. The previously stored coverage result, if any, is unchanged.", o);
        Assert.DoesNotContain("Total", o);
        Assert.DoesNotContain("Coverage stored", o);
    }

    [Fact]
    public async Task Run_without_a_report_words_the_note_for_a_user()
    {
        var fake = new CoverageFake();
        fake.Run = _ => Task.FromResult<Result<CoverageRunReport>>(new CoverageRunReport(Tests(true), null,
            "No coverage was collected: the test run could not find the collector. Reference the 'coverlet.collector' package in every test project (nuget_add). The previously stored coverage result, if any, is unchanged.", 0));

        var o = (await Make(fake).Run("/coverage run")).Replace("\n", " ");

        Assert.Contains("Reference the 'coverlet.collector' package in every test project. The previously stored", o);
        Assert.DoesNotContain("nuget_add", o);
    }

    [Fact]
    public async Task Run_shows_a_handler_error_in_the_users_terms()
    {
        var fake = new CoverageFake();
        fake.Run = _ => Task.FromResult(Result<CoverageRunReport>.Fail("coverage.unsupported_collector", "… which coverage_run cannot drive …"));
        var o = (await Make(fake).Run("/coverage run")).Replace("\n", " ");
        Assert.Contains("Microsoft.Testing.Extensions.CodeCoverage", o);
        Assert.Contains("Reference the coverlet.collector package", o);
        Assert.DoesNotContain("coverage_run", o);

        fake.Run = _ => Task.FromResult(Result<CoverageRunReport>.Fail("shell.denied", "The command is not allowed."));
        Assert.Contains("The command is not allowed.", await Make(fake).Run("/coverage run"));
    }

    [Fact]
    public async Task Run_cancelled_with_Ctrl_C_says_so_and_shows_no_numbers()
    {
        using var cts = new CancellationTokenSource();
        var fake = new CoverageFake();
        var started = new TaskCompletionSource();
        fake.Run = async ct => { started.SetResult(); await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); };
        var sut = Make(fake, ct: cts.Token);

        var running = sut.Run("/coverage run");
        await started.Task;
        cts.Cancel();
        var o = await running;

        Assert.Contains("Running tests with coverage", o);
        Assert.Contains("Coverage run cancelled. The stored result, if any, is unchanged.", o);
        Assert.DoesNotContain("Total", o);
        Assert.DoesNotContain("passed", o);
    }

    [Fact]
    public async Task Run_whose_handler_answers_a_cancellation_with_an_error_is_reported_as_cancelled_not_as_failed()
    {
        using var cts = new CancellationTokenSource();
        var fake = new CoverageFake();
        fake.Run = _ => { cts.Cancel(); return Task.FromResult(Result<CoverageRunReport>.Fail("shell.cancelled", "The command was cancelled.")); };

        var o = await Make(fake, ct: cts.Token).Run("/coverage run");

        Assert.Contains("Coverage run cancelled.", o);
        Assert.DoesNotContain("The command was cancelled.", o);
    }

    // ---- /coverage file ----

    private static Result<CoverageReport> FileReport(SourceState state = SourceState.Unchanged, string ranges = "13-14, 20-23") =>
        new CoverageReport(Info(), "src/Calc/Maths.cs", null,
            new CoverageFileDetail("src/Calc/Maths.cs", "src/Calc/Calc.csproj", state, new CoverageCount(3, 9, 1, 2), state == SourceState.Unchanged ? ranges : "",
                state == SourceState.Unchanged ? [new PartialBranch(12, 1, 2)] : []), null);

    [Fact]
    public async Task File_shows_the_uncovered_ranges_and_partial_branches()
    {
        var sut = Make(new CoverageFake { Report = FileReport() });

        var o = await sut.Run("/coverage file src/Calc/Maths.cs");

        Assert.Equal(["report:File:src/Calc/Maths.cs"], sut.Coverage.Calls);
        Assert.Contains("Coverage  measured 3 minutes ago", o);
        Assert.Contains("src/Calc/Maths.cs  (src/Calc/Calc.csproj)", o);
        Assert.Contains("  lines 33.3% (3/9)   branches 50.0% (1/2)", o);
        Assert.Contains("  Uncovered lines: 13-14, 20-23", o);
        Assert.Contains("  Partially covered branches (line: taken/total): 12: 1/2", o);
    }

    [Fact]
    public async Task File_accepts_a_quoted_path_with_spaces()
    {
        var sut = Make(new CoverageFake { Report = FileReport() });

        await sut.Run("/coverage file \"src/My Lib/Maths.cs\"");

        Assert.Equal(["report:File:src/My Lib/Maths.cs"], sut.Coverage.Calls);
    }

    [Fact]
    public async Task File_that_is_fully_covered_says_none()
    {
        var o = await Make(new CoverageFake { Report = FileReport(ranges: "") }).Run("/coverage file src/Calc/Maths.cs");

        Assert.Contains("  Uncovered lines: none", o);
    }

    [Fact]
    public async Task File_changed_since_the_measurement_gets_no_line_numbers()
    {
        var o = (await Make(new CoverageFake { Report = FileReport(SourceState.Changed) }).Run("/coverage file src/Calc/Maths.cs")).Replace("\n", " ");

        Assert.Contains("This file was changed since measured: its line numbers no longer fit. Run /coverage run again.", o);
        Assert.Contains("At the measurement: lines 33.3% (3/9)   branches 50.0% (1/2)", o);
        Assert.DoesNotContain("Uncovered lines", o);
        Assert.DoesNotContain("coverage_run", o);
    }

    [Theory]
    [InlineData("/coverage file")]
    [InlineData("/coverage file a.cs b.cs")]
    public async Task File_without_exactly_one_path_shows_its_usage(string line)
    {
        var sut = Make();

        var o = await sut.Run(line);

        Assert.Contains("Usage: /coverage file <path>", o);
        Assert.Empty(sut.Coverage.Calls);
    }

    [Fact]
    public async Task File_errors_of_the_handler_are_worded_for_the_command()
    {
        var notAFile = Make(new CoverageFake { Report = Result<CoverageReport>.Fail("coverage.not_a_file", "mode 'file' needs the path of one measured source file; 'src' covers 3 files. Use mode 'summary' or 'gaps' for a directory or project.") });
        var o = await notAFile.Run("/coverage file src");
        Assert.Contains("'src' is not one measured source file. Use /coverage gaps src for a directory or a project.", o);
        Assert.DoesNotContain("mode '", o);

        var unknown = Make(new CoverageFake { Report = Result<CoverageReport>.Fail("coverage.not_measured", "… coverage_report without 'path' shows what was measured.") });
        o = (await unknown.Run("/coverage file tests/T.cs")).Replace("\n", " ");
        Assert.Contains("The stored coverage result has no source file at or under 'tests/T.cs'.", o);
        Assert.Contains("/coverage shows what was measured.", o);
        Assert.DoesNotContain("coverage_report", o);

        var damaged = Make(new CoverageFake { Report = Result<CoverageReport>.Fail("coverage.store_invalid", "The stored coverage result is unusable (it is empty). Call coverage_run to measure again.") });
        Assert.Contains("The stored coverage result is unusable (it is empty). Run /coverage run to measure again.", await damaged.Run("/coverage file a.cs"));
    }

    // ---- /coverage gaps ----

    private static Result<CoverageReport> GapsReport(string? scope, CoverageGapsDetail detail) => new CoverageReport(Info(), scope, null, null, detail);

    [Fact]
    public async Task Gaps_lists_the_uncovered_members_in_aligned_columns()
    {
        var detail = new CoverageGapsDetail(
        [
            new CoverageGap("src/Calc/Maths.cs", "Calc.Maths.Unused(int)", "Method", 19, 23, 4, 4, 0),
            new CoverageGap("src/Calc/Maths.cs", "Calc.Maths.Sign(int)", "Method", 10, 17, 4, 2, 1),
            new CoverageGap("src/Calc/Maths.cs", "Calc.Maths.Clamp(int)", "Method", 30, 33, 2, 0, 1),
            new CoverageGap("src/Calc/Box.cs", "Calc.Box", "Type", 3, 9, 3, 1, 0),
        ], 2, 2, 1, [], []);
        var sut = Make(new CoverageFake { Report = GapsReport("src/Calc", detail) });

        var o = await sut.Run("/coverage gaps src/Calc");

        Assert.Equal(["report:Gaps:src/Calc"], sut.Coverage.Calls);
        Assert.Contains("Scope: src/Calc", o);
        Assert.Contains("  uncovered/lines  member                                        location", o);
        Assert.Contains("  4/4 never run    Calc.Maths.Unused(int)                        src/Calc/Maths.cs:19-23", o);
        Assert.Contains("  2/4 +1 partial   Calc.Maths.Sign(int)                          src/Calc/Maths.cs:10-17", o);
        Assert.Contains("  1 partial        Calc.Maths.Clamp(int)                         src/Calc/Maths.cs:30-33", o);
        Assert.Contains("  1/3              Calc.Box (initializers, primary constructor)  src/Calc/Box.cs:3-9", o);
        Assert.Contains("partial = lines whose branch conditions were only partly taken", o);
        Assert.Contains("2 more member(s); narrow with /coverage gaps <path>", o);
        Assert.Contains("1 more file(s) with uncovered lines not examined", o);
    }

    [Fact]
    public async Task Gaps_without_a_path_covers_everything_and_names_skipped_files()
    {
        var detail = new CoverageGapsDetail([new CoverageGap("a.cs", "N.A.M()", "Method", 1, 3, 2, 2, 0)], 0, 1, 0, ["src/Changed.cs"], ["src/Odd.cs"]);
        var sut = Make(new CoverageFake { Report = GapsReport(null, detail) });

        var o = await sut.Run("/coverage gaps");

        Assert.Equal(["report:Gaps:"], sut.Coverage.Calls);
        Assert.DoesNotContain("Scope:", o);
        Assert.Contains("Skipped, changed since measured; run /coverage run again (1): src/Changed.cs", o);
        Assert.Contains("Skipped, no outline available (1): src/Odd.cs", o);
    }

    [Fact]
    public async Task Gaps_with_nothing_to_list_says_why()
    {
        var none = new CoverageGapsDetail([], 0, 3, 0, [], []);
        Assert.Contains("No uncovered or partially covered member found.", await Make(new CoverageFake { Report = GapsReport(null, none) }).Run("/coverage gaps"));

        var allStale = new CoverageGapsDetail([], 0, 0, 0, ["a.cs"], []);
        var o = await Make(new CoverageFake { Report = GapsReport(null, allStale) }).Run("/coverage gaps");
        Assert.Contains("No gaps can be listed: every file with uncovered lines changed since measured.", o);
        Assert.DoesNotContain("No uncovered or partially", o);
    }

    // ---- /coverage diff ----

    [Fact]
    public async Task Diff_shows_the_coverage_of_the_changed_lines_per_file()
    {
        var report = new CoverageDiffReport(Info(), "HEAD (uncommitted changes)",
        [
            new DiffFileCoverage("src/Calc/Maths.cs", SourceState.Unchanged, 5, 3, 2, "14", [new PartialBranch(12, 1, 2)]),
            new DiffFileCoverage("src/Calc/Names.cs", SourceState.Unchanged, 2, 0, 0, "", []),
            new DiffFileCoverage("src/Calc/Old.cs", SourceState.Changed, 4, 0, 0, "", []),
        ], 2, 3, 1, ["tests/Calc.Tests/MathsTests.cs"], 1);
        var sut = Make(new CoverageFake { Diff = report });

        var o = await sut.Run("/coverage diff");

        Assert.Equal(["diff:"], sut.Coverage.Calls);
        Assert.Contains("Changes since HEAD (uncommitted changes)", o);
        Assert.Contains("2 of 3 changed coverable lines covered  66.6%", o);
        Assert.Contains("NOT in this total: 1 file(s) changed since measured. Run /coverage run again to include them.", o);
        Assert.Contains("  2/3      src/Calc/Maths.cs\n           uncovered lines: 14\n           partially covered branches (line: taken/total): 12: 1/2", o);
        Assert.Contains("  -        src/Calc/Names.cs\n           2 changed line(s), none coverable", o);
        Assert.Contains("  stale    src/Calc/Old.cs\n           changed since measured; run /coverage run again", o);
        Assert.Contains("Not in the coverage data (1; test code, files without executable lines, or code no measured test loaded): tests/Calc.Tests/MathsTests.cs", o.Replace("\n", " "));
        Assert.Contains("Ignored: 1 generated file(s).", o);
    }

    [Theory]
    [InlineData("/coverage diff checkpoint", "checkpoint")]
    [InlineData("/coverage diff origin/main", "origin/main")]
    public async Task Diff_passes_the_base_on(string line, string expected)
    {
        var sut = Make(new CoverageFake { Diff = new CoverageDiffReport(Info(), expected, [], 0, 0, 0, [], 0) });

        var o = await sut.Run(line);

        Assert.Equal([$"diff:{expected}"], sut.Coverage.Calls);
        Assert.Contains("No changed C# source lines.", o);
    }

    [Fact]
    public async Task Diff_of_a_measurement_older_than_every_change_gives_no_number()
    {
        var report = new CoverageDiffReport(Info(), "HEAD (uncommitted changes)", [new DiffFileCoverage("src/A.cs", SourceState.Changed, 4, 0, 0, "", [])], 0, 0, 1, [], 0);

        var o = (await Make(new CoverageFake { Diff = report }).Run("/coverage diff")).Replace("\n", " ");

        Assert.Contains("The measurement predates these changes: all 1 changed measured file(s) were modified after it, so there is no meaningful number. Run /coverage run, then /coverage diff again.", o);
        Assert.DoesNotContain("changed coverable lines covered", o);
        Assert.DoesNotContain("%", o);
    }

    [Fact]
    public async Task Diff_says_when_changes_lie_only_outside_measured_code_and_words_a_missing_checkpoint()
    {
        var outside = new CoverageDiffReport(Info(), "main", [], 0, 0, 0, ["tests/T.cs"], 0);
        Assert.Contains("No changed line lies in measured code.", await Make(new CoverageFake { Diff = outside }).Run("/coverage diff main"));

        var none = Make(new CoverageFake { Diff = Result<CoverageDiffReport>.Fail("coverage.no_checkpoint", "There is no checkpoint yet. Use base 'head' instead.") });
        var o = await none.Run("/coverage diff checkpoint");
        Assert.Contains("There is no checkpoint yet", o);
        Assert.Contains("Use /coverage diff for the uncommitted changes.", o);
        Assert.DoesNotContain("base 'head'", o);
    }

    // ---- arguments, help, availability ----

    [Theory]
    [InlineData("/coverage frobnicate", "Unknown subcommand 'frobnicate'.")]
    [InlineData("/coverage src/Calc/Maths.cs", "Unknown subcommand 'src/Calc/Maths.cs'.")]
    [InlineData("/coverage run a b", "Usage: /coverage [run [project]|file <path>|gaps [path]|diff [base]]")]
    [InlineData("/coverage gaps a b", "Usage: /coverage [run")]
    [InlineData("/coverage diff a b", "Usage: /coverage [run")]
    public async Task Wrong_arguments_show_the_usage_and_ask_nothing(string line, string expected)
    {
        var sut = Make();

        var o = await sut.Run(line);

        Assert.Contains(expected, o);
        Assert.Contains("/coverage [run [project]|file <path>|gaps [path]|diff [base]]", o.Replace("\n", " "));
        Assert.Empty(sut.Coverage.Calls);
    }

    [Fact]
    public async Task Subcommands_are_case_insensitive()
    {
        var sut = Make(new CoverageFake { Report = FileReport() });

        await sut.Run("/COVERAGE FILE src/Calc/Maths.cs");

        Assert.Equal(["report:File:src/Calc/Maths.cs"], sut.Coverage.Calls);
    }

    [Fact]
    public async Task Help_lists_the_command_with_its_usage()
    {
        var o = (await Make().Run("/help")).Replace("\n", " ");

        Assert.Contains("/coverage [run [project]|file <path>|gaps [path]|diff [base]]", o);
        Assert.Contains("Show test coverage", o);
    }

    [Fact]
    public async Task Without_the_coverage_service_the_command_says_it_is_unavailable()
    {
        var c = T.Console();
        var s = new NoSession();
        var r = SlashCommandRegistry.CreateDefault();

        await r.TryExecuteAsync("/coverage run", new SlashContext(c, T.Theme(c), s, s, s, r));

        Assert.Contains("Coverage is not available.", c.Output);
    }

    // ---- terminal width and redirected output ----

    private const string DeepPath = "src/Shop/Features/Orders/Processing/Internal/VeryLongOrderProcessingService.cs";

    [Fact]
    public async Task On_a_narrow_terminal_rows_are_cut_to_the_width_and_keep_the_file_name_and_the_stale_mark()
    {
        var sut = Make(new CoverageFake { Report = SummaryReport(Summary(second: SourceState.Changed, longPath: DeepPath)) }, interactive: true, width: 60);

        var o = await sut.Run("/coverage");

        var rows = Lines(o).SkipWhile(l => !l.Contains("project", StringComparison.Ordinal)).TakeWhile(l => !l.Contains("more file(s)", StringComparison.Ordinal)).ToList();
        Assert.True(rows.Count >= 6);
        Assert.All(rows, l => Assert.True(l.Length <= 59, $"{l.Length}: {l}"));
        Assert.DoesNotContain(DeepPath, o);
        var stale = Assert.Single(rows, l => l.Contains("[changed since measured]", StringComparison.Ordinal));
        Assert.Contains("...ervice.cs  [changed since measured]", stale);                // cut at the start: the end tells files apart
        Assert.Contains("     20   75.0%  ...", stale);
        Assert.Contains("  ...p.Data.csproj   20.7% (21/101)    20.0% (2/10)       4", o);     // the numbers stay whole and aligned
    }

    [Fact]
    public async Task On_a_narrow_terminal_gap_rows_are_cut_too()
    {
        var detail = new CoverageGapsDetail([new CoverageGap(DeepPath, "Shop.Features.Orders.Processing.Internal.VeryLongOrderProcessingService.Process(Order, CancellationToken)", "Method", 100, 180, 40, 40, 0)], 0, 1, 0, [], []);
        var sut = Make(new CoverageFake { Report = GapsReport(null, detail) }, interactive: true, width: 70);

        var o = await sut.Run("/coverage gaps");

        var row = Assert.Single(Lines(o), l => l.StartsWith("  40/40 never run", StringComparison.Ordinal));
        Assert.True(row.Length <= 69, row);
        Assert.EndsWith("Service.cs:100-180", row);
        Assert.Contains("  Shop.Features.", row);
    }

    [Fact]
    public async Task Details_of_a_diff_wrap_instead_of_being_cut()
    {
        var ranges = string.Join(", ", Enumerable.Range(1, 30).Select(i => $"{i * 10}-{i * 10 + 2}"));
        var report = new CoverageDiffReport(Info(), "HEAD (uncommitted changes)", [new DiffFileCoverage(DeepPath, SourceState.Unchanged, 200, 120, 30, ranges, [])], 30, 120, 0, [], 0);

        var o = await Make(new CoverageFake { Diff = report }, interactive: true, width: 50).Run("/coverage diff");

        Assert.Contains("300-302", o);                       // the last range is still there
        Assert.DoesNotContain("...", o.Split("uncovered lines:")[1]);
    }

    [Fact]
    public async Task Redirected_output_is_not_cut_and_carries_no_escape_sequences()
    {
        var fake = new CoverageFake { Report = SummaryReport(Summary(second: SourceState.Changed, longPath: DeepPath)) };
        var sut = Make(fake, interactive: false, width: 60);

        var o = await sut.Run("/coverage");

        Assert.DoesNotContain('\u001b', o);
        Assert.DoesNotContain("..." + DeepPath[^10..], o);
        Assert.Contains(DeepPath + "  [changed since measured]", o.Replace("\n", ""));   // whole, however the console wraps it
    }

    [Fact]
    public async Task A_non_interactive_console_can_run_every_subcommand_without_a_prompt()
    {
        var fake = new CoverageFake { Report = FileReport(), Diff = new CoverageDiffReport(Info(), "main", [], 0, 0, 0, [], 0) };
        fake.Run = _ => Task.FromResult<Result<CoverageRunReport>>(new CoverageRunReport(Tests(true), Summary(), null, 1));
        var sut = Make(fake, interactive: false);

        await sut.Run("/coverage run");
        await sut.Run("/coverage file src/Calc/Maths.cs");
        var o = await sut.Run("/coverage diff main");

        Assert.Equal(["run:", "report:File:src/Calc/Maths.cs", "diff:main"], fake.Calls);
        Assert.Contains("All tests passed", o);
        Assert.Contains("Uncovered lines: 13-14, 20-23", o);
        Assert.Contains("No changed C# source lines.", o);
    }

    [Fact]
    public void Percentages_are_coloured_by_two_named_thresholds()
    {
        Assert.Equal((80, 50), (CoverageCommand.GoodPercent, CoverageCommand.LowPercent));

        string Ansi(int covered)
        {
            var c = new TestConsole().EmitAnsiSequences();
            c.Profile.Capabilities.ColorSystem = Spectre.Console.ColorSystem.TrueColor;
            c.Profile.Width = 200;
            var s = new NoSession();
            var r = SlashCommandRegistry.CreateDefault();
            var total = new CoverageCount(covered, 100, 0, 0);
            var summary = new CoverageSummary(Info(), null, 1, total, [new ProjectCoverage("", 1, total)], [], 0, 0);
            var ctx = new SlashContext(c, new Theme(useColor: true, unicode: true), s, s, s, r, default, new SlashServices { Coverage = new CoverageFake { Report = SummaryReport(summary) } });
            r.TryExecuteAsync("/coverage", ctx).GetAwaiter().GetResult();
            var o = c.Output;
            var at = o.IndexOf($"{covered}.0%", StringComparison.Ordinal);
            return o[o.LastIndexOf('\u001b', at)..at];      // the escape sequence that colours the percentage
        }

        var (good, edgeGood, middle, edgeLow, low) = (Ansi(95), Ansi(80), Ansi(79), Ansi(50), Ansi(49));
        Assert.Equal(good, edgeGood);
        Assert.Equal(middle, edgeLow);
        Assert.NotEqual(good, middle);
        Assert.NotEqual(middle, low);
        Assert.NotEqual(good, low);
    }

    // ---- completion ----

    [Theory]
    [InlineData("/cov", new[] { "/coverage " })]
    [InlineData("/coverage ", new[] { "/coverage run ", "/coverage file ", "/coverage gaps ", "/coverage diff " })]
    [InlineData("/coverage g", new[] { "/coverage gaps " })]
    [InlineData("/COVERAGE   R", new[] { "/coverage run " })]
    [InlineData("/coverage d", new[] { "/coverage diff " })]
    [InlineData("/coverage x", new string[0])]
    [InlineData("/coverage file ", new string[0])]          // the subcommand is complete, a path follows
    [InlineData("/coverage file src", new string[0])]
    public void Tab_completes_the_command_and_its_subcommands(string text, string[] expected)
    {
        var registry = SlashCommandRegistry.CreateDefault();

        var items = registry.Complete(text);

        Assert.Equal(expected, items.Select(i => i.Value));
        Assert.All(items, i => Assert.False(string.IsNullOrWhiteSpace(i.Hint)));
    }

    // ---- the real container ----

    [Fact]
    public async Task Through_the_real_container_the_command_reaches_the_handlers_and_reports_that_nothing_was_measured()
    {
        await using var app = new TestComposition();
        var registry = app.Get<SlashCommandRegistry>();
        SlashContext Context() => new(app.Console, T.Theme(app.Console), app.Get<ISessionControl>(), app.Get<ISessionCatalog>(), app.Get<IUndoAction>(), registry, default, app.Get<SlashServices>());

        // A workspace without any collector: the real feature detector answers, and the advice is what to add.
        Assert.True(await registry.TryExecuteAsync("/coverage", Context()));
        Assert.Contains("No coverage collector is referenced in this workspace", app.Console.Output);
        Assert.False(await app.Get<ICoverageOperations>().HasCollectorAsync(default));

        // A test project that references coverlet: now the real report handler's "no result" is what the user is told.
        app.Write("tests/T/T.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="coverlet.collector" Version="6.0.4" /></ItemGroup></Project>""");
        var before = app.Console.Output.Length;
        foreach (var line in new[] { "/coverage", "/coverage gaps", "/coverage diff", "/coverage file src/A.cs" })
            Assert.True(await registry.TryExecuteAsync(line, Context()));

        var o = app.Console.Output[before..];
        Assert.Equal(4, o.Split("No coverage has been measured in this workspace yet.").Length - 1);
        Assert.Contains("/coverage run [project]", o);
        Assert.DoesNotContain("coverage_run", o);
        Assert.False(File.Exists(Path.Combine(app.Root, ".ass", "coverage", "coverage.json")));     // reading stored nothing

        // A request the handler's own validation refuses comes back as its message, not as an exception.
        before = app.Console.Output.Length;
        Assert.True(await registry.TryExecuteAsync("/coverage diff \"bad ref\"", Context()));
        Assert.Contains("base", app.Console.Output[before..]);
    }
}
