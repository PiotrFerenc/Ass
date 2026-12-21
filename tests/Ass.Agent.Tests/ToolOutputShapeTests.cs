using Ass.Agent.Tools;
using Ass.Application.Abstractions;
using Ass.Application.Features.Build;
using Ass.Application.Features.Ef;

namespace Ass.Agent.Tests;

/// <summary>Every shape of the EF reports as the model reads it: success, empty, failed, timed out, tool missing.</summary>
public class EfToolOutputTests
{
    private static readonly EfRun Ok = new(true, 0, false, false, "Done.");
    private static readonly EfRun Failed = new(false, 3, false, false, "Build failed.\nerror CS1002: ; expected");
    private static readonly EfRun TimedOut = new(false, -1, true, false, "partial");
    private static readonly EfRun Missing = new(false, 1, false, true, "Could not execute because the specified command or file was not found.");

    private static KeyValuePair<string, string> Kv(string k, string v) => new(k, v);

    [Fact]
    public void List_without_migrations_says_so_and_keeps_the_offline_note()
    {
        Assert.Equal("No migrations found.", EfToolOutput.List(new EfMigrationList(Ok, [], true, false)));
        var offline = EfToolOutput.List(new EfMigrationList(Ok, [], false, true));
        Assert.StartsWith("No migrations found.", offline);
        Assert.Contains("database could not be reached", offline);
    }

    [Fact]
    public void List_marks_each_migration_as_applied_pending_or_unknown()
    {
        var text = EfToolOutput.List(new EfMigrationList(Ok, [new("1_Init", true), new("2_Two", false), new("3_Three", null)], true, false));
        Assert.Equal("3 migration(s):\n1_Init  [applied]\n2_Two  [pending]\n3_Three  [unknown]", text.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Every_report_explains_a_timeout_instead_of_showing_results()
    {
        Assert.Equal("Listing migrations timed out and was killed.", EfToolOutput.List(new EfMigrationList(TimedOut, [new("1_Init", true)], true, false)));
        Assert.Equal("Generating the migration script timed out and was killed.", EfToolOutput.Script(new EfScriptReport(TimedOut, "SELECT 1")));
        Assert.Equal("Reading the DbContext info timed out and was killed.", EfToolOutput.Info(new EfDbInfoReport(TimedOut, [Kv("Database name", "shop")])));
        Assert.Equal("Adding the migration timed out and was killed.", EfToolOutput.Add(new EfAddReport(TimedOut, "AddX", ["a.cs"])));
        Assert.Equal("Removing the migration timed out and was killed.", EfToolOutput.Remove(new EfRemoveReport(TimedOut, "AddX")));
        var update = EfToolOutput.Update(new EfUpdateReport(TimedOut, "AddX", [], ["1_Init"]));
        Assert.EndsWith("Updating the database timed out and was killed.", update);
        Assert.DoesNotContain("Applied", update);
    }

    [Fact]
    public void Every_report_gives_the_install_hint_when_the_tool_is_missing()
    {
        string[] texts =
        [
            EfToolOutput.Script(new EfScriptReport(Missing, "")), EfToolOutput.Info(new EfDbInfoReport(Missing, [])),
            EfToolOutput.Add(new EfAddReport(Missing, "AddX", [])), EfToolOutput.Remove(new EfRemoveReport(Missing, null)),
            EfToolOutput.Update(new EfUpdateReport(Missing, "(latest migration)", [], [])),
        ];
        Assert.All(texts, t =>
        {
            Assert.Contains("The dotnet-ef tool is not installed.", t);
            Assert.Contains("dotnet tool install --global dotnet-ef", t);
            Assert.DoesNotContain("FAILED", t);
        });
    }

    [Fact]
    public void A_failed_run_shows_the_exit_code_and_the_output()
    {
        var text = EfToolOutput.Script(new EfScriptReport(Failed, "")).ReplaceLineEndings("\n");
        Assert.Equal("Generating the migration script FAILED (exit code 3).\nBuild failed.\nerror CS1002: ; expected", text);
        Assert.Equal("Reading the DbContext info FAILED (exit code 3).", EfToolOutput.Info(new EfDbInfoReport(Failed with { Output = "  \n" }, [])));
        Assert.StartsWith("Removing the migration FAILED (exit code 3).", EfToolOutput.Remove(new EfRemoveReport(Failed, null)));
        Assert.StartsWith("Adding the migration FAILED (exit code 3).", EfToolOutput.Add(new EfAddReport(Failed, "AddX", [])));
    }

    [Fact]
    public void A_long_failure_output_keeps_only_its_end()
    {
        var output = "FIRST-LINE\n" + new string('x', 5000) + "\nthe actual error at the end";
        var text = EfToolOutput.Add(new EfAddReport(Failed with { Output = output }, "AddX", []));
        Assert.DoesNotContain("FIRST-LINE", text);
        Assert.EndsWith("the actual error at the end", text);
        Assert.Contains("\n...", text.ReplaceLineEndings("\n"));
        Assert.True(text.Length < 2700);
    }

    [Fact]
    public void Script_distinguishes_an_empty_range_from_sql()
    {
        Assert.Equal("The script is empty (no migrations in the selected range).", EfToolOutput.Script(new EfScriptReport(Ok, " \n")));
        var sql = EfToolOutput.Script(new EfScriptReport(Ok, "CREATE TABLE [T] (Id int);")).ReplaceLineEndings("\n");
        Assert.Equal("Idempotent SQL script (review before ef_database_update):\nCREATE TABLE [T] (Id int);", sql);
    }

    [Fact]
    public void A_huge_script_is_bounded_and_says_so()
    {
        var text = EfToolOutput.Script(new EfScriptReport(Ok, new string('s', ToolOutput.MaxChars * 2)));
        Assert.Contains("[output truncated:", text);
        Assert.True(text.Length < ToolOutput.MaxChars + 200);
    }

    [Fact]
    public void Info_lists_the_key_value_lines_or_says_there_are_none()
    {
        Assert.Equal("No database info reported.", EfToolOutput.Info(new EfDbInfoReport(Ok, [])));
        var text = EfToolOutput.Info(new EfDbInfoReport(Ok, [Kv("Provider name", "Npgsql"), Kv("Database name", "shop")])).ReplaceLineEndings("\n");
        Assert.Equal("Provider name: Npgsql\nDatabase name: shop", text);
    }

    [Fact]
    public void Rendering_redacts_credentials_even_if_the_report_still_holds_them()
    {
        var text = EfToolOutput.Info(new EfDbInfoReport(Ok, [Kv("Data source", "Host=db;Password=hunter2")]));
        Assert.DoesNotContain("hunter2", text);
        Assert.Contains("Password=***", text);
    }

    [Fact]
    public void Add_lists_the_files_or_points_to_git_status()
    {
        var with = EfToolOutput.Add(new EfAddReport(Ok, "AddX", ["src/M/1_AddX.cs", "src/M/Snap.cs"])).ReplaceLineEndings("\n");
        Assert.Equal("Migration 'AddX' created.\nGenerated/updated files:\n  src/M/1_AddX.cs\n  src/M/Snap.cs\nReview the generated code, then use ef_script_migrations before ef_database_update.", with);
        var without = EfToolOutput.Add(new EfAddReport(Ok, "AddX", []));
        Assert.Contains("(the file list was not reported; check git_status)", without);
        Assert.DoesNotContain("Generated/updated files:", without);
    }

    [Fact]
    public void Remove_names_the_migration_when_it_is_known()
    {
        Assert.Equal("Migration '1_AddX' removed.", EfToolOutput.Remove(new EfRemoveReport(Ok, "1_AddX")));
        Assert.Equal("Last migration removed.", EfToolOutput.Remove(new EfRemoveReport(Ok, null)));
    }

    [Fact]
    public void Update_always_states_target_and_database_before_the_outcome()
    {
        var applied = EfToolOutput.Update(new EfUpdateReport(Ok, "2_Two", [Kv("Provider name", "Npgsql"), Kv("Database name", "shop")], ["1_Init", "2_Two"])).ReplaceLineEndings("\n");
        Assert.Equal("DATABASE UPDATE\nTarget migration: 2_Two\nTarget database: Provider name=Npgsql, Database name=shop\nApplied 2 migration(s):\n  1_Init\n  2_Two", applied);

        var nothing = EfToolOutput.Update(new EfUpdateReport(Ok, "(latest migration)", [], [])).ReplaceLineEndings("\n");
        Assert.Equal("DATABASE UPDATE\nTarget migration: (latest migration)\nThe database was modified or already up to date (no 'Applying migration' lines reported).", nothing);

        var failed = EfToolOutput.Update(new EfUpdateReport(Failed, "2_Two", [Kv("Database name", "shop")], ["1_Init"])).ReplaceLineEndings("\n");
        Assert.StartsWith("DATABASE UPDATE\nTarget migration: 2_Two\nTarget database: Database name=shop\nUpdating the database FAILED (exit code 3).", failed);
        Assert.DoesNotContain("Applied", failed);
    }

    [Fact]
    public void Update_to_zero_is_flagged_as_reverting_everything()
    {
        Assert.StartsWith("DATABASE UPDATE (REVERTING ALL MIGRATIONS)", EfToolOutput.Update(new EfUpdateReport(Ok, "0", [], [])));
        Assert.DoesNotContain("REVERTING", EfToolOutput.Update(new EfUpdateReport(Ok, "10_Ten", [], [])));
    }
}

/// <summary>Testing group renderers: list_tests, run_affected_tests, preview_format_code, apply_format_code.</summary>
public class TestingToolOutputTests
{
    private static readonly MSBuildReport NoDiagnostics = new([], 0, 0, 0);
    private static TestReport Green(int passed) => new(true, 0, false, false, new TestRunReport(true, passed, 0, 0, passed, [], 0), NoDiagnostics, null);

    private static ListTestsReport Listed(IReadOnlyList<string> tests, int total) => new(true, 0, false, tests, total, NoDiagnostics, null);

    [Fact]
    public void List_tests_explains_timeout_empty_and_no_match()
    {
        Assert.Equal("Listing tests timed out and was killed.", TestingToolOutput.ListTests(new ListTestsReport(false, -1, true, [], 0, NoDiagnostics, null)));
        Assert.Equal("No tests found.", TestingToolOutput.ListTests(Listed([], 0)));
        Assert.Equal("No test name matches the filter (12 tests in total).", TestingToolOutput.ListTests(Listed([], 12)));
        Assert.Equal("2 test(s):\nA.One\nA.Two", TestingToolOutput.ListTests(Listed(["A.One", "A.Two"], 2)).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void List_tests_is_capped_and_says_how_many_names_were_left_out()
    {
        var names = Enumerable.Range(1, 320).Select(i => $"T.M{i:000}").ToList();
        var text = TestingToolOutput.ListTests(Listed(names, 320));
        Assert.Contains("T.M300", text);
        Assert.DoesNotContain("T.M301", text);
        Assert.EndsWith("[results truncated: 20 more test(s) omitted; narrow with filter or project]", text);
    }

    [Fact]
    public void List_tests_build_failure_shows_only_the_errors_with_locations_and_the_raw_tail()
    {
        var build = new MSBuildReport(
        [
            new BuildDiagnostic(BuildSeverity.Error, "CS1002", "; expected", "src/A.cs", 4, 9, "src/A.csproj"),
            new BuildDiagnostic(BuildSeverity.Error, "CS0246", "type not found", "src/B.cs", 7, null, null),
            new BuildDiagnostic(BuildSeverity.Error, "NU1101", "Unable to find package", "src/A.csproj", null, null, null),
            new BuildDiagnostic(BuildSeverity.Warning, "CS0168", "unused", "src/A.cs", 1, 1, null),
        ], 3, 1, 0);
        var text = TestingToolOutput.ListTests(new ListTestsReport(false, 1, false, [], 0, build, "raw end")).ReplaceLineEndings("\n");
        Assert.Equal(
            "Listing tests FAILED (exit code 1): 3 build error(s).\nsrc/A.cs(4,9): error CS1002: ; expected\nsrc/B.cs(7,1): error CS0246: type not found\nsrc/A.csproj: error NU1101: Unable to find package\nEnd of the raw output:\nraw end",
            text);
    }

    [Fact]
    public void Affected_run_reports_each_project_its_filter_and_what_was_left_out()
    {
        var report = new AffectedTestsReport(["src/Core/A.cs", "src/Core/B.cs"],
            [new AffectedRun("tests/Core.Tests/Core.Tests.csproj", "FullyQualifiedName~A", Green(3)), new AffectedRun("tests/Web.Tests/Web.Tests.csproj", null, Green(7))],
            ["Unmapped: README.md"], 2);
        var text = TestingToolOutput.Affected(report).ReplaceLineEndings("\n");
        Assert.StartsWith("Affected test run: 2 project(s) for 2 changed file(s).\n\n== tests/Core.Tests/Core.Tests.csproj  [filter: FullyQualifiedName~A]\nAll tests passed: passed 3, failed 0, skipped 0, total 3.\n", text);
        Assert.Contains("\n== tests/Web.Tests/Web.Tests.csproj\nAll tests passed: passed 7,", text);
        Assert.Contains("[2 more affected test project(s) not run: pass fewer paths]", text);
        Assert.EndsWith("Unmapped: README.md", text);
    }

    [Fact]
    public void Affected_run_without_omissions_has_no_omission_line()
    {
        var text = TestingToolOutput.Affected(new AffectedTestsReport(["a.cs"], [new AffectedRun("t/T.csproj", null, Green(1))], [], 0));
        Assert.DoesNotContain("not run", text);
        Assert.Contains("1 project(s) for 1 changed file(s)", text);
    }

    [Fact]
    public void Affected_run_with_nothing_mapped_says_what_was_considered_and_what_to_do()
    {
        var text = TestingToolOutput.Affected(new AffectedTestsReport(["README.md", "docs/a.md"], [], ["No test project references src/X."], 0)).ReplaceLineEndings("\n");
        Assert.Equal("No tests were run: no changed file maps to a test project.\nChanged files considered: 2.\nNo test project references src/X.\nUse run_tests with an explicit project to run tests anyway.", text);
        Assert.DoesNotContain("Changed files considered", TestingToolOutput.Affected(new AffectedTestsReport([], [], [], 0)));
    }

    private static FormatPreview Preview(string? id, IReadOnlyList<FormatIssue> issues, int count, int omitted = 0, bool ok = true, int exit = 0, bool timedOut = false, string? tail = null) =>
        new(id, null, ["a.cs", "b.cs"], issues, count, omitted, ok, exit, timedOut, tail, new Dictionary<string, string>());

    [Fact]
    public void Format_preview_explains_timeout_failure_and_nothing_to_do()
    {
        Assert.Equal("dotnet format timed out and was killed.", TestingToolOutput.RenderPreview(Preview(null, [], 0, ok: false, timedOut: true)));
        Assert.Equal("dotnet format failed (exit code 1).\nUnable to locate a project", TestingToolOutput.RenderPreview(Preview(null, [], 0, ok: false, exit: 1, tail: "Unable to locate a project")).ReplaceLineEndings("\n"));
        Assert.Equal("dotnet format failed (exit code 2).", TestingToolOutput.RenderPreview(Preview(null, [], 0, ok: false, exit: 2)));
        Assert.Equal("No formatting changes needed in 2 file(s).", TestingToolOutput.RenderPreview(Preview(null, [], 0)));
    }

    [Fact]
    public void Format_preview_groups_issues_by_file_and_reports_omitted_ones()
    {
        FormatIssue[] issues = [new("a.cs", 2, 1, "WHITESPACE", "Fix whitespace"), new("b.cs", 9, 5, "IDE0055", "Fix formatting"), new("a.cs", 5, 3, "WHITESPACE", "Fix whitespace")];
        var text = TestingToolOutput.RenderPreview(Preview("fmt-1", issues, 10, omitted: 7)).ReplaceLineEndings("\n");
        Assert.StartsWith("Preview id: fmt-1\ndotnet format would change 2 file(s); 10 issue(s):\n\na.cs\n  2:1 WHITESPACE Fix whitespace\n  5:3 WHITESPACE Fix whitespace\n\nb.cs\n  9:5 IDE0055 Fix formatting\n[7 more issue(s) omitted]\n", text);
        Assert.EndsWith("call apply_format_code with this preview id (the user must approve).", text);
        Assert.DoesNotContain("omitted]", TestingToolOutput.RenderPreview(Preview("fmt-2", issues, 3)));
    }

    [Fact]
    public void Format_applied_reports_the_files_and_the_size_of_the_change_not_the_diff()
    {
        var withDiff = TestingToolOutput.RenderApplied(new FormatApplied(["a.cs", "b.cs"], "--- a.cs\n+++ a.cs\n-class A{}\n+class A { }\n+\n", true));
        Assert.StartsWith("Formatted. Files: a.cs, b.cs\nChanged lines: +2 -1.", withDiff);
        Assert.DoesNotContain("class A", withDiff);
        Assert.Equal("Formatted. Files: a.cs\n(no git diff available; the files may be untracked or unchanged)", TestingToolOutput.RenderApplied(new FormatApplied(["a.cs"], "", false)));
    }
}

public class ProjectToolOutputTests
{
    [Fact]
    public void Info_spells_out_defaults_flags_references_and_notes()
    {
        var bare = new ProjectDescription("src/Lib/Lib.csproj", "Lib", "Microsoft.NET.Sdk", [], null, null, null, null, true, true, ["src/Core/Core.csproj", "src/Util/Util.csproj"],
            [new PackageRefInfo("Serilog", null, true), new PackageRefInfo("xunit", "2.9.0", false)], ["Directory.Build.props merged"]);
        var text = ProjectToolOutput.Info([bare]).ReplaceLineEndings("\n");
        Assert.Equal(
            "Lib (src/Lib/Lib.csproj)\n" +
            "  sdk: Microsoft.NET.Sdk; target frameworks: (none); output type: Library (default)\n" +
            "  LangVersion: (default); Nullable: (not set); ImplicitUsings: (not set); test project: yes; central package management: yes\n" +
            "  project references: src/Core/Core.csproj, src/Util/Util.csproj\n" +
            "  package references:\n" +
            "    Serilog (no version) (central)\n" +
            "    xunit 2.9.0\n" +
            "  note: Directory.Build.props merged", text);
    }

    [Fact]
    public void Info_of_a_project_without_references_and_of_no_project()
    {
        var p = new ProjectDescription("A.csproj", "A", "Microsoft.NET.Sdk.Web", ["net9.0", "net10.0"], "Exe", "13", "enable", "disable", false, false, [], [], []);
        var text = ProjectToolOutput.Info([p]);
        Assert.Contains("target frameworks: net9.0, net10.0; output type: Exe", text);
        Assert.Contains("LangVersion: 13; Nullable: enable; ImplicitUsings: disable; test project: no; central package management: no", text);
        Assert.Contains("project references: (none)", text);
        Assert.Contains("package references: (none)", text);
        Assert.DoesNotContain("note:", text);
        Assert.Equal("", ProjectToolOutput.Info([]));
    }

    [Fact]
    public void Graph_lists_adjacency_cycles_layer_findings_namespace_uses_and_notes()
    {
        var g = new DependencyGraph(["App", "Core", "Infra"],
            [new GraphEdge("App", "Infra"), new GraphEdge("App", "Core"), new GraphEdge("Infra", "Core"), new GraphEdge("Core", "Infra")],
            [["Core", "Infra"]], ["Core -> Infra points outward (Domain < Infrastructure)"],
            [new NamespaceUse("App", "App.Web", "Core", "Core.Orders"), new NamespaceUse("App", "", "Infra", "Infra.Db")], ["namespace list capped at 2"]);
        var text = ProjectToolOutput.Graph(g).ReplaceLineEndings("\n");
        Assert.Equal(
            "Projects: 3, references: 4\n" +
            "App -> Core, Infra\n" +
            "Core -> Infra\n" +
            "Infra -> Core\n" +
            "\n" +
            "Cycles:\n" +
            "  CYCLE: Core <-> Infra\n" +
            "Layer findings:\n" +
            "  Core -> Infra points outward (Domain < Infrastructure)\n" +
            "Namespace uses across projects (from using directives):\n" +
            "  App:App.Web -> Core:Core.Orders\n" +
            "  App:(global) -> Infra:Infra.Db\n" +
            "note: namespace list capped at 2", text);
    }

    [Fact]
    public void Graph_of_an_isolated_project_has_no_optional_sections()
    {
        var text = ProjectToolOutput.Graph(new DependencyGraph(["Solo"], [], [], [], [], [])).ReplaceLineEndings("\n");
        Assert.Equal("Projects: 1, references: 0\nSolo -> (none)\n\nCycles: none", text);
    }
}
