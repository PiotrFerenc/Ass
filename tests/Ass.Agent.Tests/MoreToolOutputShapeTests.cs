using Ass.Agent.Tools;
using Ass.Application.Features.Build;
using Ass.Application.Features.NuGet;
using Ass.Application.Models;

namespace Ass.Agent.Tests;

public class NuGetToolOutputTests
{
    [Fact]
    public void Search_without_hits_says_so_after_the_source_problems()
    {
        var text = NuGetToolOutput.Search(new SearchReport([], ["Source 'corp' unreachable"])).ReplaceLineEndings("\n");
        Assert.Equal("Note: Source 'corp' unreachable\nNo packages found.", text);
    }

    [Fact]
    public void Search_hit_shows_downloads_and_a_single_line_description_only_when_known()
    {
        var text = NuGetToolOutput.Search(new SearchReport(
        [
            new PackageSearchHit("Serilog", "4.4.2", 3822715923, "Simple .NET\n   logging\twith structure", "serilog"),
            new PackageSearchHit("Bare", "1.0.0", null, "  ", null),
        ], [])).ReplaceLineEndings("\n");
        Assert.Equal("Serilog 4.4.2  (3,822,715,923 downloads)\n    Simple .NET logging with structure\nBare 1.0.0", text);
    }

    [Fact]
    public void Outdated_report_marks_transitive_packages_and_counts_the_omitted_ones()
    {
        var report = new PackageListReport(
            [new OutdatedPackage("src/A/A.csproj", "net10.0", "Newtonsoft.Json", "12.0.1", "12.0.1", "13.0.4", false), new OutdatedPackage("src/A/A.csproj", "net10.0", "System.Memory", "", "4.5.4", "4.6.0", true)], 5,
            [new VulnerablePackage("src/A/A.csproj", "net10.0", "Newtonsoft.Json", "12.0.1", false, [new Vulnerability("High", "https://github.com/advisories/GHSA-1"), new Vulnerability("Low", null)]),
             new VulnerablePackage("src/A/A.csproj", "net10.0", "Old.Lib", "1.0.0", true, [new Vulnerability("Critical", null)])], 3,
            true, ["src/Lib/Lib.csproj: No assets file was found. Please run restore."]);
        var text = NuGetToolOutput.Outdated(report).ReplaceLineEndings("\n");
        Assert.Equal(
            "Note: src/Lib/Lib.csproj: No assets file was found. Please run restore.\n" +
            "Outdated packages (7):\n" +
            "src/A/A.csproj [net10.0] Newtonsoft.Json: 12.0.1 -> 13.0.4\n" +
            "src/A/A.csproj [net10.0] System.Memory: 4.5.4 -> 4.6.0 (transitive)\n" +
            "[results truncated: 5 more outdated packages omitted]\n" +
            "Vulnerable packages (5):\n" +
            "src/A/A.csproj [net10.0] Newtonsoft.Json 12.0.1: High https://github.com/advisories/GHSA-1; Low\n" +
            "src/A/A.csproj [net10.0] Old.Lib 1.0.0 (transitive): Critical\n" +
            "[results truncated: 3 more vulnerable packages omitted]", text);
    }

    [Fact]
    public void Outdated_report_says_nothing_about_vulnerabilities_that_were_not_checked()
    {
        Assert.Equal("No outdated packages.", NuGetToolOutput.Outdated(new PackageListReport([], 0, [], 0, false, [])));
        Assert.Equal("No outdated packages.\nNo known vulnerable packages.", NuGetToolOutput.Outdated(new PackageListReport([], 0, [], 0, true, [])).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Add_report_distinguishes_timeout_failure_no_change_and_success()
    {
        const string cmd = "dotnet add a.csproj package X";
        Assert.Equal($"Command: {cmd}\nFAILED: the command timed out and was killed.", NuGetToolOutput.Add(new NuGetAddReport([new(cmd, false, -1, true, null)], [], [])).ReplaceLineEndings("\n"));
        Assert.Equal($"Command: {cmd}\nFAILED (exit code 1).\n\nEnd of the output:\nerror: NU1101", NuGetToolOutput.Add(new NuGetAddReport([new(cmd, false, 1, false, "error: NU1101")], [], [])).ReplaceLineEndings("\n"));
        Assert.Equal($"Command: {cmd}\nPackage added.\nNo project file changed (the package may already be referenced at this version).", NuGetToolOutput.Add(new NuGetAddReport([new(cmd, true, 0, false, null)], [], [])).ReplaceLineEndings("\n"));
        Assert.Equal($"Command: {cmd}\nPackage added.\n\n--- a.csproj\n+++ a.csproj\n+ <PackageReference Include=\"X\" />", NuGetToolOutput.Add(new NuGetAddReport([new(cmd, true, 0, false, null)], [], [new FileChange("a.csproj", "--- a.csproj\n+++ a.csproj\n+ <PackageReference Include=\"X\" />")])).ReplaceLineEndings("\n"));
        Assert.Equal("1 of 3 packages added.\nCommand: one\nPackage added.\nCommand: two\nFAILED (exit code 1).\nNot run because of the failure:\n  three\n\nEnd of the output:\nwhy\n\nDIFF",
            NuGetToolOutput.Add(new NuGetAddReport([new("one", true, 0, false, null), new("two", false, 1, false, "why")], ["three"], [new FileChange("a.csproj", "DIFF")])).ReplaceLineEndings("\n"));
    }
}

public class BuildToolOutputShapeTests
{
    private static readonly MSBuildReport None = new([], 0, 0, 0);

    [Fact]
    public void Build_headline_covers_timeout_warnings_and_failure()
    {
        Assert.Equal("Build timed out and was killed.", BuildToolOutput.Build(new BuildReport(false, -1, true, None, null)));
        Assert.Equal("Build succeeded.", BuildToolOutput.Build(new BuildReport(true, 0, false, None, null)));
        var warned = BuildToolOutput.Build(new BuildReport(true, 0, false, new MSBuildReport([new BuildDiagnostic(BuildSeverity.Warning, "CS0168", "unused", "src/A.cs", 3, null, null)], 0, 1, 4), null)).ReplaceLineEndings("\n");
        Assert.Equal("Build succeeded with 1 warning(s).\nsrc/A.cs(3,1): warning CS0168: unused\n[4 more diagnostic(s) omitted; build a single project to see them]", warned);
    }

    [Fact]
    public void Diagnostics_without_a_file_or_line_and_repeated_ones_are_rendered_compactly()
    {
        var report = new MSBuildReport(
        [
            new BuildDiagnostic(BuildSeverity.Error, "MSB1009", "Project file does not exist.", null, null, null, null),
            new BuildDiagnostic(BuildSeverity.Error, "NU1101", "Unable to find package X", "src/A.csproj", null, null, null),
            new BuildDiagnostic(BuildSeverity.Error, "CS1002", "; expected", "A.cs", 4, 9, null),
            new BuildDiagnostic(BuildSeverity.Error, "CS1002", "; expected", null, null, null, null),
            new BuildDiagnostic(BuildSeverity.Error, "CS1002", "; expected", "C.cs", null, null, null),
        ], 5, 0, 0);
        var text = BuildToolOutput.Build(new BuildReport(false, 1, false, report, null)).ReplaceLineEndings("\n");
        Assert.Equal(
            "Build FAILED (exit code 1): 5 error(s), 0 warning(s).\n" +
            "error MSB1009: Project file does not exist.\n" +
            "src/A.csproj: error NU1101: Unable to find package X\n" +
            "A.cs(4,9): error CS1002: ; expected (x3, also in: ?, C.cs)", text);
    }

    [Fact]
    public void Unparsed_build_output_is_shown_as_the_raw_tail()
    {
        var text = BuildToolOutput.Build(new BuildReport(false, 134, false, None, "Unhandled exception. System.OutOfMemoryException")).ReplaceLineEndings("\n");
        Assert.Equal("Build FAILED (exit code 134): 0 error(s), 0 warning(s).\nNo diagnostics could be parsed; end of the raw output:\nUnhandled exception. System.OutOfMemoryException", text);
    }

    [Fact]
    public void Test_headline_covers_timeout_build_failure_and_success_with_or_without_a_summary()
    {
        var green = new TestRunReport(true, 5, 0, 1, 6, [], 0);
        Assert.Equal("Test run timed out and was killed.", BuildToolOutput.Tests(new TestReport(false, -1, true, false, green, None, null)));
        Assert.Equal("All tests passed: passed 5, failed 0, skipped 1, total 6.", BuildToolOutput.Tests(new TestReport(true, 0, false, false, green, None, null)));
        Assert.Equal("No test matches the filter; nothing was run.", BuildToolOutput.Tests(new TestReport(true, 0, false, false, new TestRunReport(false, 0, 0, 0, 0, [], 0), None, null) { NothingMatched = true }));
        Assert.Equal("All tests passed: passed 1, failed 0, skipped 0, total 1.\nWARNING: no test matches 'Typo'; check the name.",
            BuildToolOutput.Tests(new TestReport(true, 0, false, false, new TestRunReport(true, 1, 0, 0, 1, [], 0), None, null) { UnmatchedFilters = ["Typo"] }).ReplaceLineEndings("\n"));
        Assert.Equal("Tests succeeded (no summary line found).", BuildToolOutput.Tests(new TestReport(true, 0, false, false, new TestRunReport(false, 0, 0, 0, 0, [], 0), None, null)));

        var build = new MSBuildReport([new BuildDiagnostic(BuildSeverity.Error, "CS1002", "; expected", "A.cs", 4, 9, null)], 1, 2, 0);
        var failedBuild = BuildToolOutput.Tests(new TestReport(false, 1, false, true, new TestRunReport(false, 0, 0, 0, 0, [], 0), build, null)).ReplaceLineEndings("\n");
        Assert.Equal("Build FAILED, tests did not run: 1 error(s), 2 warning(s). Fix the build first.\nA.cs(4,9): error CS1002: ; expected", failedBuild);
    }

    [Fact]
    public void A_failed_test_shows_its_location_only_as_far_as_it_is_known()
    {
        var tests = new TestRunReport(true, 0, 3, 0, 3, [new TestFailure("T.WithLine", "boom", "T.cs", 7), new TestFailure("T.FileOnly", null, "T.cs", null), new TestFailure("T.Nowhere", "a\nb", null, 9)], 0);
        var text = BuildToolOutput.Tests(new TestReport(false, 1, false, false, tests, None, null)).ReplaceLineEndings("\n");
        Assert.Equal("Tests FAILED (exit code 1): failed 3, passed 0, skipped 0, total 3.\nFAILED T.WithLine  at T.cs:7\n  boom\nFAILED T.FileOnly  at T.cs\nFAILED T.Nowhere\n  a\n  b", text);
    }

    [Fact]
    public void A_short_failure_message_is_not_touched()
    {
        Assert.Equal("Expected: 1\nActual: 2\n   at A.B()", BuildToolOutput.TrimFailureMessage("Expected: 1\r\nActual: 2\r\n   at A.B()"));
        var longMessage = string.Join('\n', Enumerable.Range(1, 12).Select(i => "line " + i));
        Assert.EndsWith("line 8\n[4 more message/stack line(s) omitted]", BuildToolOutput.TrimFailureMessage(longMessage));
    }
}

public class NavigationAndListOutputTests
{
    private static readonly SourceLocation Loc = new("Baz.cs", 9, 5, 9, 8);

    [Fact]
    public void Call_hierarchy_without_entries_names_the_root()
    {
        Assert.Equal("Ns.Foo.Bar(): no callers or callees found.", ToolOutput.CallHierarchy(new CallHierarchy("Ns.Foo.Bar()", [], 0)));
    }

    [Fact]
    public void Call_hierarchy_groups_callers_and_callees_and_indents_by_depth()
    {
        var h = new CallHierarchy("Ns.Foo.Bar()",
            [new CallEntry(1, "caller", "Ns.Baz.Run()", Loc), new CallEntry(2, "caller", "Ns.Main()", null), new CallEntry(1, "callee", "Ns.Db.Save()", Loc)], 3);
        var text = ToolOutput.CallHierarchy(h).ReplaceLineEndings("\n");
        Assert.Equal(
            "Ns.Foo.Bar()\nCallers (who calls this):\n  Ns.Baz.Run() at Baz.cs:9:5\n    Ns.Main() at (no source location)\nCallees (what this calls):\n  Ns.Db.Save() at Baz.cs:9:5", text);
    }

    [Fact]
    public void Call_hierarchy_prints_a_truncation_marker_as_it_is_and_adds_the_general_line_only_without_one()
    {
        var marked = ToolOutput.CallHierarchy(new CallHierarchy("R()", [new CallEntry(1, "caller", "A()", Loc), new CallEntry(0, "caller", "[40 more callers omitted]", null)], 42));
        Assert.EndsWith("\n[40 more callers omitted]", marked.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("reduce depth", marked);

        var unmarked = ToolOutput.CallHierarchy(new CallHierarchy("R()", [new CallEntry(1, "caller", "A()", Loc)], 42));
        Assert.EndsWith("[results truncated: showing 1 of 42 entries; reduce depth]", unmarked);
    }

    [Fact]
    public void Symbol_details_omit_what_is_not_known()
    {
        var bare = ToolOutput.SymbolDetails(new SymbolDetails("Foo", "Class", "class Foo", "Internal", [], [], null, null, null, null, null)).ReplaceLineEndings("\n");
        Assert.Equal("Class Foo\nSignature: class Foo\nAccessibility: Internal\nLocation: (no source location)", bare);

        var full = ToolOutput.SymbolDetails(new SymbolDetails("Bar", "Method", "public int Bar()", "Public", ["static", "async"], ["Obsolete"], "Does bar.", "Foo", "Ns", "App", Loc)).ReplaceLineEndings("\n");
        Assert.Equal("Method Bar\nSignature: public int Bar()\nAccessibility: Public\nModifiers: static, async\nAttributes: Obsolete\nContaining type: Foo\nNamespace: Ns\nAssembly: App\nLocation: Baz.cs:9:5\nSummary: Does bar.", full);
    }

    [Fact]
    public void Type_members_name_the_declaring_type_of_inherited_members_and_report_truncation()
    {
        var t = new TypeMembers("Ns.Foo", "Class", null, [new MemberEntry("Method", "public int Bar()", "Public", "Ns.Foo"), new MemberEntry("Method", "public string ToString()", "Public", "System.Object")], 9);
        var text = ToolOutput.TypeMembers(t).ReplaceLineEndings("\n");
        Assert.Equal("Class Ns.Foo (9 members)\n  Method: public int Bar()\n  Method: public string ToString()   (from System.Object)\n[results truncated: showing 2 of 9 members]", text);
        Assert.Equal("Class Ns.Foo [App] (0 members)", ToolOutput.TypeMembers(new TypeMembers("Ns.Foo", "Class", "App", [], 0)));
    }

    [Fact]
    public void A_list_longer_than_the_cap_says_how_many_entries_were_left_out_and_how_to_narrow()
    {
        var lines = Enumerable.Range(1, ToolOutput.MaxListLines + 25).Select(i => "f" + i);
        var plain = ToolOutput.Lines(lines, "empty");
        Assert.EndsWith($"f{ToolOutput.MaxListLines}\n[results truncated: 25 more entries omitted]", plain.ReplaceLineEndings("\n"));
        Assert.EndsWith("[results truncated: 25 more entries omitted; narrow the glob]", ToolOutput.Lines(lines, "empty", "narrow the glob"));
        Assert.Equal("empty", ToolOutput.Lines([], "empty", "narrow the glob"));
    }

    [Fact]
    public void A_symbol_without_container_or_signature_is_one_line()
    {
        Assert.Equal("Namespace Ns at (no source location)", ToolOutput.Symbol(new SymbolInfo("Ns", "Namespace", "", "", null)));
        Assert.Equal("No implementations or overrides found.", ToolOutput.Implementations([]));
        Assert.Equal("No references found.", ToolOutput.References(new ReferenceList("Ns.Foo", 0, 0, [], Distribution.Empty), null));
        Assert.Equal("No declarations found.", ToolOutput.Outline([]));
        Assert.Equal("No diagnostics.", ToolOutput.Diagnostics([]));
    }

    [Fact]
    public void A_single_target_note_among_diagnostics_is_a_plain_note()
    {
        var text = ToolOutput.Diagnostics([new DiagnosticInfo("ASS-SINGLE-TARGET", DiagnosticSeverityLevel.Info, "Only net10.0 was analysed.", null), new DiagnosticInfo("CS0168", DiagnosticSeverityLevel.Warning, "unused", null)]).ReplaceLineEndings("\n");
        Assert.Equal("Note: Only net10.0 was analysed.\nWarning CS0168 (no source location): unused", text);
    }
}
