using Ass.Application.Abstractions;
using Ass.Application.Features.Build;
using Ass.Application.Features.Files;
using Ass.Application.Features.NuGet;
using Ass.Application.Features.Project;
using Ass.Application.Models;

namespace Ass.Application.Tests;

/// <summary>Shapes of real dotnet output the parsers must cope with beyond the plain cases in BuildTests.</summary>
public class ParserEdgeCaseTests
{
    [Fact]
    public void Legacy_vstest_count_block_gives_the_totals_when_there_is_no_summary_line()
    {
        const string output = "Test Run Failed.\nTotal tests: 5\n     Passed: 3\n     Failed: 1\n    Skipped: 1\n Total time: 1.2 Seconds\n";
        var r = DotnetTestOutputParser.Parse(output);
        Assert.True(r.SummaryFound);
        Assert.Equal((1, 3, 1, 5), (r.Failed, r.Passed, r.Skipped, r.Total));
    }

    [Fact]
    public void Legacy_counts_are_ignored_when_the_summary_line_is_present_or_no_test_ran()
    {
        var both = DotnetTestOutputParser.Parse("Total tests: 99\n     Passed: 99\nPassed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2, Duration: 1 ms - A.dll (net10.0)\n");
        Assert.Equal((0, 2, 2), (both.Failed, both.Passed, both.Total));

        var none = DotnetTestOutputParser.Parse("Total tests: 0\n     Passed: 0\n");
        Assert.False(none.SummaryFound);
        Assert.Equal(0, none.Total);
    }

    [Fact]
    public void Captured_console_output_of_a_failed_test_is_not_part_of_its_message()
    {
        const string output = """
              Failed Shop.Tests.CartTests.Adds [4 ms]
              Error Message:
               Assert.True() Failure
              Stack Trace:
                 at Shop.Tests.CartTests.Adds() in /r/tests/CartTests.cs:line 12
              Standard Output Messages:
             debug: connecting to db
                 at Fake.Frame() in /r/tests/Other.cs:line 99
              Standard Error Messages:
             warn: slow

            Failed!  - Failed:     1, Passed:     0, Skipped:     0, Total:     1, Duration: 4 ms - Shop.Tests.dll (net10.0)
            """;
        var f = Assert.Single(DotnetTestOutputParser.Parse(output, "/r").Failures);
        Assert.Equal("Assert.True() Failure", f.Message);
        Assert.Equal(("tests/CartTests.cs", 12), (f.Path, f.Line));
    }

    [Fact]
    public void Failures_without_any_summary_still_count_as_failed()
    {
        // output cut off (timeout, byte limit) before the summary line
        var r = DotnetTestOutputParser.Parse("  Failed A.One [1 ms]\n  Error Message:\n   boom\n  Failed A.Two [1 ms]\n");
        Assert.False(r.SummaryFound);
        Assert.Equal(2, r.Failed);
        Assert.Equal(["A.One", "A.Two"], r.Failures.Select(f => f.Name));
        Assert.Equal("boom", r.Failures[0].Message);
        Assert.Null(r.Failures[1].Message);
    }

    [Fact]
    public void A_count_too_large_for_an_int_loses_only_its_own_line()
    {
        const string output = "Failed!  - Failed: 99999999999999999999, Passed: 1, Skipped: 0, Total: 1\n  Failed A.One [1 ms]\n  Error Message:\n   boom\nFailed!  - Failed:     1, Passed:     2, Skipped:     0, Total:     3, Duration: 1 ms - A.dll (net10.0)\n";
        var r = DotnetTestOutputParser.Parse(output);
        Assert.Equal((1, 2, 3), (r.Failed, r.Passed, r.Total));
        Assert.Equal("A.One", Assert.Single(r.Failures).Name);
    }

    [Fact]
    public void An_extremely_long_line_is_cut_instead_of_being_matched_whole()
    {
        var r = DotnetTestOutputParser.Parse("  Failed A.One [1 ms]\n  Error Message:\n   " + new string('x', 10_000) + "\nPassed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1\n");
        var f = Assert.Single(r.Failures);
        Assert.Equal(DotnetTestOutputParser.MaxMessageChars + 3, f.Message!.Length);
        Assert.EndsWith("...", f.Message);
        Assert.Equal(1, r.Failed);   // the parsed failure outweighs a summary that claims none
    }

    [Fact]
    public void Zero_max_failures_keeps_the_counts_but_no_failure_details()
    {
        var r = DotnetTestOutputParser.Parse("  Failed A.One [1 ms]\n  Failed A.Two [1 ms]\n", null, 0);
        Assert.Empty(r.Failures);
        Assert.Equal(2, r.OmittedFailures);
        Assert.Equal(2, r.Failed);
    }

    [Theory]
    [InlineData("/home/dev/app/src/A.cs", "/home/dev/app", "src/A.cs")]
    [InlineData("/home/dev/app/src/A.cs", "/home/dev/app/", "src/A.cs")]
    [InlineData(@"C:\work\app\src\A.cs", @"C:\work\app", "src/A.cs")]
    [InlineData("/home/dev/app2/src/A.cs", "/home/dev/app", "/home/dev/app2/src/A.cs")]          // sibling directory sharing the prefix
    [InlineData("/usr/share/dotnet/sdk/10.0.100/Microsoft.Common.targets", "/home/dev/app", "/usr/share/dotnet/sdk/10.0.100/Microsoft.Common.targets")]
    [InlineData("  src/A.cs ", "/home/dev/app", "src/A.cs")]
    [InlineData("/home/dev/app/src/A.cs", null, "/home/dev/app/src/A.cs")]
    [InlineData("/home/dev/app/src/A.cs", "", "/home/dev/app/src/A.cs")]
    public void Paths_are_made_relative_only_inside_the_workspace(string path, string? root, string expected) =>
        Assert.Equal(expected, MSBuildOutputParser.Relative(path, root));

    [Fact]
    public void A_diagnostic_from_an_sdk_file_outside_the_workspace_keeps_its_absolute_path()
    {
        const string line = "/usr/share/dotnet/sdk/10.0.100/Microsoft.Common.CurrentVersion.targets(2413,5): warning MSB3277: Found conflicts between different versions of \"X\". [/home/dev/app/src/A.csproj]";
        var d = Assert.Single(MSBuildOutputParser.Parse(line, "/home/dev/app").Diagnostics);
        Assert.Equal("/usr/share/dotnet/sdk/10.0.100/Microsoft.Common.CurrentVersion.targets", d.Path);
        Assert.Equal("src/A.csproj", d.Project);
        Assert.Equal((BuildSeverity.Warning, "MSB3277", 2413, 5), (d.Severity, d.Code, d.Line, d.Column));
    }

    [Fact]
    public void Warnings_promoted_to_errors_and_multi_line_messages()
    {
        const string output = """
            /r/src/A.cs(10,5): error CS8602: Dereference of a possibly null reference. [/r/src/A.csproj]
            /r/src/A.cs(11,9): error CA2000: Call System.IDisposable.Dispose on object created by 'new X()' before all references to it are out of scope [/r/src/A.csproj]
                continuation of the previous message that is not a diagnostic on its own
            /r/src/A.cs(12,1): warning CS0168: The variable 'e' is declared but never used [/r/src/A.csproj]
            """;
        var r = MSBuildOutputParser.Parse(output, "/r");
        Assert.Equal((2, 1), (r.ErrorCount, r.WarningCount));
        Assert.Equal(["CS8602", "CA2000", "CS0168"], r.Diagnostics.Select(d => d.Code));
        Assert.All(r.Diagnostics, d => Assert.Equal("src/A.cs", d.Path));
        Assert.DoesNotContain("continuation", string.Join("\n", r.Diagnostics.Select(d => d.Message)));
    }

    // ---- dotnet package search / dotnet list package (JSON) ----

    [Fact]
    public void Search_json_with_missing_or_oddly_typed_fields_keeps_what_is_usable()
    {
        const string json = """
            warn : some banner before the document
            {
              "problems": [ "plain text problem", { "text": "  no level  " }, { "level": "error", "text": "with level" }, { "level": "warning", "text": " " }, 42 ],
              "searchResult": [
                { "sourceName": "no packages here" },
                { "packages": "not an array" },
                { "packages": [
                    { "latestVersion": "1.0.0" },
                    { "id": "NoVersion" },
                    { "id": "TextDownloads", "latestVersion": "2.0.0", "totalDownloads": "12" },
                    { "id": "FractionDownloads", "latestVersion": "2.0.0", "totalDownloads": 1.5 },
                    { "id": "novERSION", "latestVersion": "9.9.9" },
                    { "id": 7 }
                ] }
              ]
            }
            """;
        var r = NuGetOutputParser.ParseSearch(json)!;
        Assert.Equal(["plain text problem", "no level", "error: with level"], r.Problems);
        Assert.Equal([("NoVersion", "?"), ("TextDownloads", "2.0.0"), ("FractionDownloads", "2.0.0")], r.Hits.Select(h => (h.Id, h.LatestVersion)));
        Assert.All(r.Hits, h => Assert.Null(h.Downloads));
    }

    [Fact]
    public void Search_json_without_a_result_list_is_an_empty_result_not_a_failure()
    {
        var r = NuGetOutputParser.ParseSearch("{ \"version\": 2, \"searchResult\": {} }")!;
        Assert.Empty(r.Hits);
        Assert.Empty(r.Problems);
        Assert.Null(NuGetOutputParser.ParseSearch("[ { \"id\": \"x\" } ]"));        // no object at all
        Assert.Null(NuGetOutputParser.ParseSearch("log line {not json} trailing"));
    }

    [Fact]
    public void Package_list_json_with_gaps_uses_placeholders_and_skips_entries_without_an_id()
    {
        const string json = """
            {
              "projects": [
                { "frameworks": "none" },
                { "path": "C:\\Work\\App\\src\\A\\A.csproj",
                  "problems": [ { "level": "warning", "text": "NU1603: approximate match" } ],
                  "frameworks": [
                    { "topLevelPackages": [
                        { "resolvedVersion": "1.0.0", "latestVersion": "2.0.0" },
                        { "id": "Both", "latestVersion": "2.0.0", "vulnerabilities": [ { "advisoryurl": "https://example.test/a" }, { "severity": "High" } ] },
                        { "id": "UpToDate", "resolvedVersion": "3.0.0" }
                      ],
                      "transitivePackages": { "not": "an array" } },
                    { "framework": "net10.0", "transitivePackages": [ { "id": "Deep", "requestedVersion": "", "resolvedVersion": "1.1.0", "latestVersion": "1.2.0" } ] }
                  ] }
              ]
            }
            """;
        var r = NuGetOutputParser.ParseList(json, @"c:\work\app")!;
        Assert.Equal(["src/A/A.csproj: warning: NU1603: approximate match"], r.Problems);
        Assert.Equal(
            [new OutdatedPackage("src/A/A.csproj", "?", "Both", "", "?", "2.0.0", false), new OutdatedPackage("src/A/A.csproj", "net10.0", "Deep", "", "1.1.0", "1.2.0", true)],
            r.Outdated);
        var v = Assert.Single(r.Vulnerable);
        Assert.Equal(("src/A/A.csproj", "?", "Both", "?", false), (v.Project, v.Framework, v.Id, v.Resolved, v.Transitive));
        Assert.Equal([new Vulnerability("Unknown", "https://example.test/a"), new Vulnerability("High", null)], v.Vulnerabilities);
    }

    [Fact]
    public void Package_list_paths_outside_the_root_or_without_a_root_stay_as_printed()
    {
        const string json = "{ \"projects\": [ { \"path\": \"/other/B/B.csproj\", \"problems\": [ \"broken\" ] }, { \"problems\": [ \"nameless\" ] } ] }";
        Assert.Equal(["/other/B/B.csproj: broken", "?: nameless"], NuGetOutputParser.ParseList(json, "/ws")!.Problems);
        Assert.Equal(["/other/B/B.csproj: broken", "?: nameless"], NuGetOutputParser.ParseList(json, null)!.Problems);
        Assert.Empty(NuGetOutputParser.ParseList("{ \"projects\": 5 }", "/ws")!.Problems);
    }

    // ---- request validation the model can trip over ----

    [Theory]
    [InlineData("set_property", "Nullable", "enable", null, true)]
    [InlineData("remove_package_reference", "Serilog", null, null, true)]
    [InlineData("add_item", "InternalsVisibleTo", null, "My.Tests", true)]
    [InlineData("remove_item", "Compile", "Old.cs", null, true)]
    [InlineData("remove_item", "Compile", " ", " ", false)]
    [InlineData("remove_project_reference", "Core", "", null, false)]
    [InlineData("SET_PROPERTY", "Nullable", "enable", null, false)]        // operation names are case-sensitive
    [InlineData(" ", "Nullable", "enable", null, false)]
    [InlineData("set_property", "Null\0able", "enable", null, false)]
    [InlineData("set_property", "Nullable", "en\0able", null, false)]
    [InlineData("add_item", "Compile", "a.cs", "a\0.cs", false)]
    public void Project_edit_operation_validation(string op, string name, string? value, string? include, bool valid) =>
        Assert.Equal(valid, new PreviewEditProjectFilesQuery([new(["a.csproj"], [new ProjectEditOperation(op, name, value, include)])]).Validate() is null);

    [Fact]
    public void Project_edit_rejects_missing_null_and_too_many_operations_and_names_the_allowed_ones()
    {
        Assert.NotNull(new PreviewEditProjectFilesQuery([new(["a.csproj"], null!)]).Validate());
        var unknown = new PreviewEditProjectFilesQuery([new(["a.csproj"], [null!])]).Validate();
        Assert.Contains("Allowed: add_item, add_package_reference, add_project_reference, remove_item", unknown!.Message);
        var op = new ProjectEditOperation("set_property", "A", "b");
        Assert.Null(new PreviewEditProjectFilesQuery([new(["a.csproj"], Enumerable.Repeat(op, 50).ToList())]).Validate());
        Assert.Contains("At most 50", new PreviewEditProjectFilesQuery([new(["a.csproj"], Enumerable.Repeat(op, 51).ToList())]).Validate()!.Message);
        Assert.NotNull(new GetDependencyGraphQuery("a\0").Validate());
        Assert.NotNull(new GetDependencyGraphQuery(null, "Domain\0,App").Validate());
        Assert.Equal(["Domain", "App", "Cli"], new GetDependencyGraphQuery(null, "Domain > App>Cli,").LayerList);
        Assert.Empty(new GetDependencyGraphQuery(null, "  ").LayerList);
    }

    [Fact]
    public void File_requests_reject_missing_text_and_non_positive_ranges()
    {
        Assert.NotNull(new PreviewWriteFileQuery("a.cs", null!).Validate());
        Assert.NotNull(new WriteFileCommand("a.cs", null!).Validate());
        Assert.Null(new WriteFileCommand("a.cs", "").Validate());                       // an empty file is a valid file
        Assert.NotNull(new EditFileCommand("a.cs", "old", null!).Validate());
        Assert.NotNull(new PreviewEditFileQuery("a.cs", "", "new").Validate());
        Assert.Null(new EditFileCommand("a.cs", "old", "").Validate());                 // deleting text
        Assert.NotNull(new GrepFilesQuery(null!).Validate());
        Assert.NotNull(new GrepFilesQuery(new GrepOptions("x", null, false, 0)).Validate());
        Assert.NotNull(new GlobFilesQuery("a\0").Validate());
        Assert.NotNull(new ReadFileQuery("a.cs", 0).Validate());
        Assert.NotNull(new ReadFileQuery("a.cs", 1, 0).Validate());
        Assert.Null(new ReadFileQuery("a.cs", 1, 1).Validate());
    }
}
