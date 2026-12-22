using Ass.Agent.Runtime;
using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Features.Build;
using Ass.Application.Features.Coverage;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Agent.Tests;

/// <summary>The coverage tools as the model sees them: registration, exact output shapes, and how a stale or failing measurement reads.</summary>
public class CoverageToolTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ScriptShell(Func<ShellRequest, (int Exit, string Output)> script) : IShellRunner
    {
        public List<string> Ran { get; } = [];
        public Task<Result<ShellResult>> RunAsync(ShellRequest request, CancellationToken ct)
        {
            Ran.Add(request.Command);
            var (exit, output) = script(request);
            return Task.FromResult(Result<ShellResult>.Ok(new ShellResult(exit, output, false, false, TimeSpan.Zero)));
        }
    }

    private sealed class Diffs(string diff) : ICheckpointService
    {
        public Task<Result<Checkpoint>> CreateAsync(string label, CancellationToken ct) => Task.FromResult(Result<Checkpoint>.Ok(new Checkpoint("c", label, Now)));
        public Task<Result<IReadOnlyList<Checkpoint>>> ListAsync(CancellationToken ct) => Task.FromResult(Result<IReadOnlyList<Checkpoint>>.Ok([new Checkpoint("c9", "before turn 3", Now)]));
        public Task<Result<RestoreReport>> RestoreAsync(string checkpointId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<string>> DiffWorkingTreeAsync(string baseRef, string? pathPattern, CancellationToken ct) => Task.FromResult(Result<string>.Ok(diff));
        public Task<Result<string>> DiffSinceCheckpointAsync(string checkpointId, string? pathPattern, CancellationToken ct) => Task.FromResult(Result<string>.Ok(diff));
    }

    private sealed class OutlineNav(Func<string, IReadOnlyList<OutlineNode>> outline) : ICodeNavigation
    {
        public Task<Result<IReadOnlyList<OutlineNode>>> GetOutlineAsync(string path, CancellationToken ct) => Task.FromResult(Result<IReadOnlyList<OutlineNode>>.Ok(outline(path)));
        public Task<Result<IReadOnlyList<SymbolInfo>>> FindSymbolsAsync(string query, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<SymbolInfo>> GoToDefinitionAsync(SymbolRef symbol, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<ReferenceInfo>>> FindReferencesAsync(SymbolRef symbol, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<SymbolInfo>>> GetTypeHierarchyAsync(SymbolRef type, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<SymbolInfo>>> FindImplementationsAsync(SymbolRef symbol, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<CallHierarchy>> GetCallHierarchyAsync(SymbolRef method, int depth, bool includeCallees, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<SymbolDetails>> GetSymbolDetailsAsync(SymbolRef symbol, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<TypeMembers>> GetTypeMembersAsync(string qualifiedTypeName, bool includeInherited, bool includeNonPublic, CancellationToken ct) => throw new NotSupportedException();
    }

    private const string Passed = "Passed!  - Failed:     0, Passed:     7, Skipped:     0, Total:     7, Duration: 1 s - T.dll (net10.0)";
    private const string FailedRun = "  Failed N.T.Breaks [3 ms]\n  Error Message:\n   Assert.Equal() Failure\nFailed!  - Failed:     1, Passed:     6, Skipped:     0, Total:     7, Duration: 1 s - T.dll (net10.0)";

    private static string Cobertura(string root) =>
        $"""
         <?xml version="1.0" encoding="utf-8"?>
         <coverage version="1.9"><sources><source>{root}/</source></sources><packages><package name="App"><classes>
         <class name="N.A" filename="src/App/A.cs"><lines>
           <line number="5" hits="1" branch="True" condition-coverage="50% (1/2)" /><line number="6" hits="0" /><line number="7" hits="0" /><line number="9" hits="2" />
         </lines></class>
         <class name="N.B" filename="src/App/B.cs"><lines><line number="1" hits="3" /></lines></class>
         </classes></package></packages></coverage>
         """;

    private static ToolHost Host(ScriptShell? shell = null, string diff = "", Func<string, IReadOnlyList<OutlineNode>>? outline = null)
    {
        var host = new ToolHost(s =>
        {
            if (shell is not null) s.AddSingleton<IShellRunner>(shell);
            s.AddSingleton<ICheckpointService>(new Diffs(diff));
            s.AddSingleton<TimeProvider>(new Clock());
            if (outline is not null) s.AddSingleton<ICodeNavigation>(new OutlineNav(outline));
        });
        host.Policy.Decide = _ => CommandDecision.Allow;
        host.Coverage.Sources["src/App/A.cs"] = "a v1";
        host.Coverage.Sources["src/App/B.cs"] = "b v1";
        return host;
    }

    /// <summary>A stored result measured three minutes before <see cref="Now"/>.</summary>
    private static void Store(ToolHost host, bool testsPassed = true, string? project = null, string? filter = null)
    {
        host.Coverage.Sources["src/Lib/C.cs"] = "c v1";
        host.Coverage.Stored = CoverageSerializer.Serialize(new CoverageData(Now.AddMinutes(-3), project, filter, "coverlet", "1",
            testsPassed ? new CoverageTestOutcome(true, false, 7, 0, 0, 7) : new CoverageTestOutcome(false, false, 6, 1, 0, 7),
        [
            new CoverageFile("src/App/A.cs", "src/App/App.csproj", new SourceStamp(4, 1, "a v1"),
                [new LineHit(5, 1), new LineHit(6, 0), new LineHit(7, 0), new LineHit(9, 2), new LineHit(12, 0), new LineHit(30, 0)], [new BranchPoint(5, 1, 2), new BranchPoint(9, 2, 2)]),
            new CoverageFile("src/App/B.cs", "src/App/App.csproj", new SourceStamp(4, 1, "b v1"), [new LineHit(1, 3)], []),
            new CoverageFile("src/Lib/C.cs", "src/Lib/Lib.csproj", new SourceStamp(4, 1, "c v1"), [new LineHit(2, 0), new LineHit(3, 0)], []),
        ]));
    }

    [Fact]
    public void Tool_names_registration_and_approval()
    {
        using var host = new ToolHost();
        Assert.Equal(["coverage_run", "coverage_report", "coverage_diff"], ToolNames.CoverageAll);
        foreach (var name in ToolNames.CoverageAll)
        {
            Assert.Contains(name, ToolNames.All);
            Assert.DoesNotContain(name, ToolNames.AlwaysApproval);   // same footing as run_tests
            Assert.All(SubAgentProfile.All, p => Assert.DoesNotContain(name, p.AllowedTools));
            Assert.IsNotType<ApprovalRequiredAIFunction>(host.Tools.Single(t => t.Name == name));
        }
        Assert.Contains("slower", host.Tools.Single(t => t.Name == ToolNames.CoverageRun).Description);
    }

    [Fact]
    public async Task Coverage_run_reports_the_test_outcome_first_then_totals_and_the_worst_files()
    {
        ToolHost? host = null;
        var shell = new ScriptShell(_ => { host!.Coverage.Raw.Add(("g/coverage.cobertura.xml", Cobertura(host.Dir.Path))); return (0, Passed); });
        using (host = Host(shell))
        {
            var text = await host.Call("coverage_run", ("project", "tests/App.Tests"));

            Assert.Equal("""
                All tests passed: passed 7, failed 0, skipped 0, total 7.

                Coverage stored (1 report(s) merged, coverlet; only project tests/App.Tests).
                Total: lines 60.0% (3/5), branches 50.0% (1/2), 2 file(s).
                Most uncovered lines (uncovered | line coverage | file):
                  2 | 50.0% | src/App/A.cs
                """.ReplaceLineEndings("\n"), text);
            Assert.Equal(["dotnet test tests/App.Tests --nologo --collect:\"XPlat Code Coverage\" --results-directory \".ass/coverage/run-1\""], shell.Ran);
            Assert.Equal(host.Coverage.Begun, host.Coverage.Ended);
            Assert.NotNull(host.Coverage.Stored);
        }
    }

    [Fact]
    public async Task Coverage_of_a_failing_run_is_never_presented_as_if_the_tests_passed()
    {
        ToolHost? host = null;
        var shell = new ScriptShell(_ => { host!.Coverage.Raw.Add(("coverage.cobertura.xml", Cobertura(host.Dir.Path))); return (1, FailedRun); });
        using (host = Host(shell))
        {
            var text = await host.Call("coverage_run");
            Assert.StartsWith("Tests FAILED (exit code 1): failed 1, passed 6, skipped 0, total 7.\nFAILED N.T.Breaks", text);
            Assert.Contains("\nThe tests FAILED: the coverage below is that of a failing run.\nCoverage stored (1 report(s) merged, coverlet).\nTotal: lines 60.0% (3/5)", text);

            // The stored result remembers it, so later reports say it too.
            Assert.StartsWith("Coverage measured just now (2026-12-21 12:00 UTC, coverlet; its tests FAILED (1 failed of 7)).", await host.Call("coverage_report"));
        }
    }

    [Fact]
    public async Task Coverage_run_without_a_report_says_why_and_keeps_the_old_result()
    {
        using var host = Host(new ScriptShell(_ => (1, "/ws/src/A.cs(3,5): error CS1002: ; expected [/ws/src/App.csproj]")));
        host.Coverage.Stored = "old";
        var text = await host.Call("coverage_run");
        Assert.StartsWith("Build FAILED, tests did not run: 1 error(s)", text);
        Assert.EndsWith("No coverage was collected because the build failed. The previously stored coverage result, if any, is unchanged.", text);
        Assert.Equal("old", host.Coverage.Stored);
    }

    [Fact]
    public async Task Coverage_report_summary_has_the_age_the_project_table_and_the_changed_flag()
    {
        using var host = Host();
        Store(host);
        host.Coverage.Sources["src/Lib/C.cs"] = "c v2";

        Assert.Equal("""
            Coverage measured 3 minutes ago (2026-12-21 11:57 UTC, coverlet; tests passed (7)).
            Total: lines 33.3% (3/9), branches 75.0% (3/4), 3 file(s).
            1 of these file(s) changed since the measurement: their numbers describe the old content. Run coverage_run again.
            Per project (lines | branches | files):
              src/App/App.csproj: 42.8% (3/7) | 75.0% (3/4) | 2
              src/Lib/Lib.csproj: 0.0% (0/2) | n/a (0/0) | 1
            Most uncovered lines (uncovered | line coverage | file):
              4 | 33.3% | src/App/A.cs
              2 | 0.0% | src/Lib/C.cs  [changed since measured; run coverage_run again]
            """.ReplaceLineEndings("\n"), await host.Call("coverage_report"));

        var scoped = await host.Call("coverage_report", ("path", "src/App"), ("mode", "summary"));
        Assert.Contains("\nScope: src/App\nTotal: lines 42.8% (3/7), branches 75.0% (3/4), 2 file(s).\n", scoped);
        Assert.DoesNotContain("src/Lib", scoped);
    }

    [Fact]
    public async Task Coverage_report_states_a_partial_measurement()
    {
        using var host = Host();
        Store(host, project: "tests/App.Tests", filter: "Name~A");
        Assert.StartsWith("Coverage measured 3 minutes ago (2026-12-21 11:57 UTC, coverlet; tests passed (7); only project tests/App.Tests; only tests matching 'Name~A').",
            await host.Call("coverage_report"));
    }

    [Fact]
    public async Task Coverage_report_file_mode_lists_ranges_and_partial_branches()
    {
        using var host = Host();
        Store(host);
        Assert.Equal("""
            Coverage measured 3 minutes ago (2026-12-21 11:57 UTC, coverlet; tests passed (7)).
            src/App/A.cs (src/App/App.csproj)
            Lines 33.3% (2/6), branches 75.0% (3/4).
            Uncovered lines: 6-7, 12, 30
            Partially covered branches (line: taken/total): 5: 1/2
            """.ReplaceLineEndings("\n"), await host.Call("coverage_report", ("path", "src/App/A.cs"), ("mode", "file")));

        Assert.EndsWith("src/App/B.cs (src/App/App.csproj)\nLines 100.0% (1/1), branches n/a (0/0).\nUncovered lines: none.",
            await host.Call("coverage_report", ("path", "src/App/B.cs"), ("mode", "FILE")));
    }

    [Fact]
    public async Task Coverage_report_never_lists_stale_ranges_of_a_changed_file()
    {
        using var host = Host();
        Store(host);
        host.Coverage.Sources["src/App/A.cs"] = "a v2";
        var text = await host.Call("coverage_report", ("path", "src/App/A.cs"), ("mode", "file"));
        Assert.EndsWith("src/App/A.cs (src/App/App.csproj)\nThis file changed since measured; run coverage_run again. At the measurement it had: lines 33.3% (2/6), branches 75.0% (3/4).", text);
        Assert.DoesNotContain("Uncovered lines", text);
        Assert.DoesNotContain("6-7", text);

        host.Coverage.Sources.Remove("src/App/A.cs");
        Assert.Contains("This file was deleted or moved since measured; run coverage_run again.", await host.Call("coverage_report", ("path", "src/App/A.cs"), ("mode", "file")));
    }

    [Fact]
    public async Task Coverage_report_gaps_mode_names_the_uncovered_members()
    {
        using var host = Host(outline: path => path == "src/App/A.cs"
            ? [new OutlineNode("N", "Namespace", 1, [new OutlineNode("A", "Class", 3, [
                new OutlineNode("First()", "Method", 5, [], 8), new OutlineNode("Second(int)", "Method", 9, [], 13), new OutlineNode("Name", "Property", 30, [], 30)], 40)], 41)]
            : [new OutlineNode("C", "Class", 1, [], 5)]);
        Store(host);
        host.Coverage.Sources["src/Stale.cs"] = "new";
        var data = CoverageSerializer.Deserialize(host.Coverage.Stored).Value;
        host.Coverage.Stored = CoverageSerializer.Serialize(data with { Files = [.. data.Files, new CoverageFile("src/Stale.cs", "", new SourceStamp(3, 1, "old"), [new LineHit(1, 0)], [])] });

        Assert.Equal("""
            Coverage measured 3 minutes ago (2026-12-21 11:57 UTC, coverlet; tests passed (7)).
            Uncovered members (uncovered/coverable lines | member | location):
              2/3 +1 partial branch line(s) | N.A.First() | src/App/A.cs:5-8
              2/2 never run | C (code outside members: initializers, primary constructor) | src/Lib/C.cs:1-5
              1/2 | N.A.Second(int) | src/App/A.cs:9-13
              1/1 never run | N.A.Name | src/App/A.cs:30-30
            Skipped, changed since measured; run coverage_run again (1): src/Stale.cs
            """.ReplaceLineEndings("\n"), await host.Call("coverage_report", ("mode", "gaps")));

        var scoped = await host.Call("coverage_report", ("path", "src/Lib"), ("mode", "gaps"));
        Assert.Contains("\nScope: src/Lib\n", scoped);
        Assert.DoesNotContain("N.A.", scoped);
    }

    [Fact]
    public async Task Coverage_diff_reports_changed_lines_only()
    {
        const string diff = """
            diff --git a/src/App/A.cs b/src/App/A.cs
            --- a/src/App/A.cs
            +++ b/src/App/A.cs
            @@ -4,0 +5,4 @@
            +a
            +b
            +c
            +// comment on line 8
            diff --git a/src/App/B.cs b/src/App/B.cs
            --- a/src/App/B.cs
            +++ b/src/App/B.cs
            @@ -1 +1 @@
            -x
            +y
            diff --git a/src/Lib/C.cs b/src/Lib/C.cs
            --- a/src/Lib/C.cs
            +++ b/src/Lib/C.cs
            @@ -9 +9 @@
            -x
            +y
            diff --git a/tests/T/ATests.cs b/tests/T/ATests.cs
            new file mode 100644
            --- /dev/null
            +++ b/tests/T/ATests.cs
            @@ -0,0 +1 @@
            +class ATests;
            """;
        using var host = Host(diff: diff);
        Store(host);

        Assert.Equal("""
            Coverage measured 3 minutes ago (2026-12-21 11:57 UTC, coverlet; tests passed (7)).
            Changes since HEAD (uncommitted changes):
            2 of 4 changed coverable lines covered (50.0%).
              src/App/A.cs: 1/3 covered; uncovered: 6-7; partial branches: 5: 1/2
              src/App/B.cs: 1/1 covered
              src/Lib/C.cs: 1 changed line(s), none coverable
            Not in the coverage data (1; test code, files without executable lines, or code no measured test loaded): tests/T/ATests.cs
            """.ReplaceLineEndings("\n"), await host.Call("coverage_diff"));

        Assert.Contains("\nChanges since the last checkpoint (before turn 3):\n", await host.Call("coverage_diff", ("base", "checkpoint")));
        Assert.Contains("\nChanges since main:\n", await host.Call("coverage_diff", ("base", "main")));
    }

    [Fact]
    public async Task Coverage_diff_says_plainly_when_the_measurement_predates_the_change()
    {
        const string diff = "diff --git a/src/App/A.cs b/src/App/A.cs\n--- a/src/App/A.cs\n+++ b/src/App/A.cs\n@@ -6 +6 @@\n-x\n+y\n";
        using var host = Host(diff: diff);
        Store(host);
        host.Coverage.Sources["src/App/A.cs"] = "a v2";

        Assert.Equal("""
            Coverage measured 3 minutes ago (2026-12-21 11:57 UTC, coverlet; tests passed (7)).
            Changes since HEAD (uncommitted changes):
            The measurement predates these changes: all 1 changed measured file(s) were modified after it, so there is no meaningful number. Run coverage_run, then coverage_diff again.
              src/App/A.cs: changed since measured; run coverage_run again
            """.ReplaceLineEndings("\n"), await host.Call("coverage_diff"));
    }

    [Fact]
    public async Task Coverage_diff_keeps_stale_files_out_of_the_total_and_handles_no_changes()
    {
        const string diff = "diff --git a/src/App/A.cs b/src/App/A.cs\n--- a/src/App/A.cs\n+++ b/src/App/A.cs\n@@ -6 +6 @@\n-x\n+y\ndiff --git a/src/App/B.cs b/src/App/B.cs\n--- a/src/App/B.cs\n+++ b/src/App/B.cs\n@@ -1 +1 @@\n-x\n+y\n";
        using (var host = Host(diff: diff))
        {
            Store(host);
            host.Coverage.Sources["src/App/A.cs"] = "a v2";
            var text = await host.Call("coverage_diff");
            Assert.Contains("\n1 of 1 changed coverable lines covered (100.0%).\nNOT in this total: 1 file(s) changed after the measurement. Run coverage_run again to include them.\n", text);
        }
        using (var host = Host(diff: ""))
        {
            Store(host);
            Assert.EndsWith("Changes since HEAD (uncommitted changes):\nNo changed C# source lines.", await host.Call("coverage_diff"));
        }
    }

    [Fact]
    public async Task Without_a_stored_result_the_reading_tools_point_to_coverage_run()
    {
        using var host = Host();
        const string expected = "ERROR [coverage.no_result]: No coverage has been measured in this workspace yet. Call coverage_run first.";
        Assert.Equal(expected, await host.Call("coverage_report"));
        Assert.Equal(expected, await host.Call("coverage_report", ("mode", "gaps")));
        Assert.Equal(expected, await host.Call("coverage_diff"));
    }

    [Fact]
    public void The_renderer_bounds_its_output()
    {
        var files = Enumerable.Range(0, 2_000).Select(i => new DiffFileCoverage($"src/Some/Long/Directory/Name/File{i:0000}.cs", SourceState.Unchanged, 9, 9, 0, "1-9", [])).ToList();
        var info = new CoverageRunInfo(Now, TimeSpan.Zero, null, null, "coverlet", new CoverageTestOutcome(true, false, 1, 0, 0, 1));
        var text = CoverageToolOutput.Diff(new CoverageDiffReport(info, "main", files, 0, 18_000, 0, Enumerable.Range(0, 500).Select(i => $"tests/T{i}.cs").ToList(), 0));
        Assert.True(text.Length <= ToolOutput.MaxChars + 200, text.Length.ToString());
        Assert.Contains("[1940 more changed file(s) omitted]", text);
        Assert.Contains("... (492 more)", text);

        var timedOut = CoverageToolOutput.Report(new CoverageReport(info with { Tests = new CoverageTestOutcome(false, true, 0, 0, 0, 0) }, null,
            new CoverageSummary(info, null, 0, default, [], [], 0, 0), null, null));
        Assert.Contains("its test run TIMED OUT (partial)", timedOut);
        Assert.Contains("No source file of the workspace was measured", timedOut);
    }

    // ---- runtime rules that follow from "coverage_run runs the tests" ----

    [Fact]
    public void An_older_coverage_run_result_is_superseded_by_a_newer_one()
    {
        static string Big(string tag) => tag + new string('x', 20_000);
        var messages = new List<ChatMessage> { new(ChatRole.User, "go") };
        var id = 0;
        void Tool(string name, string result, params (string Key, object? Value)[] args)
        {
            var call = "c" + id++;
            messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(call, name, args.ToDictionary(a => a.Key, a => a.Value))]));
            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call, result)]));
        }
        Tool("coverage_run", Big("RUN-1"));
        Tool("coverage_run", Big("RUN-OTHER"), ("project", "tests/B"));
        Tool("coverage_report", Big("REPORT-1"));
        Tool("coverage_run", Big("RUN-2"));
        Tool("coverage_report", Big("REPORT-2"));
        messages.Add(new ChatMessage(ChatRole.Assistant, "ok"));
        messages.Add(new ChatMessage(ChatRole.User, "turn A"));
        messages.Add(new ChatMessage(ChatRole.Assistant, "a"));
        messages.Add(new ChatMessage(ChatRole.User, "turn B"));

        HistoryPruner.Prune(messages, new HistoryPruningOptions { TriggerChars = 30_000, MinBatchChars = 10_000, KeepRecentTurns = 2 });

        var results = messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result!.ToString()!).ToList();
        Assert.Equal("[Result removed by the application to save context: a newer coverage_run result exists. Call coverage_run again if you need it.]", results[0]);
        Assert.StartsWith("RUN-OTHER", results[1]);   // other arguments: another measurement
        Assert.StartsWith("REPORT-1", results[2]);    // reading tools are not state queries of their own
        Assert.StartsWith("RUN-2", results[3]);
        Assert.StartsWith("REPORT-2", results[4]);
    }

    [Fact]
    public void A_passing_coverage_run_starts_like_a_passing_test_run()
    {
        // AgentRunner accepts a verifying tool's result as "verified" by this prefix; coverage_run must keep producing it.
        var tests = new TestReport(true, 0, false, false, new TestRunReport(true, 3, 0, 0, 3, [], 0), new MSBuildReport([], 0, 0, 0), null);
        Assert.StartsWith("All tests passed", CoverageToolOutput.Run(new CoverageRunReport(tests, null, "note", 0)));
        Assert.StartsWith("Tests FAILED", CoverageToolOutput.Run(new CoverageRunReport(tests with { Succeeded = false, ExitCode = 1 }, null, null, 0)));
    }
}
