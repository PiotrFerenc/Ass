using System.Text;
using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Coverage;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

/// <summary>Cobertura reading and merging on small literal reports.</summary>
public class CoberturaMergerTests
{
    private const string Root = "/ws";

    internal static string Report(string sources, string classes) =>
        $"""
         <?xml version="1.0" encoding="utf-8"?>
         <coverage line-rate="0.5" version="1.9">
           <sources>{sources}</sources>
           <packages><package name="P"><classes>{classes}</classes></package></packages>
         </coverage>
         """;

    internal static string Class(string filename, string lines, string name = "N.C") =>
        $"""<class name="{name}" filename="{filename}"><methods><method name="M" signature="()"><lines>{lines}</lines></method></methods><lines>{lines}</lines></class>""";

    internal static string Line(int number, int hits, string? condition = null) =>
        condition is null ? $"""<line number="{number}" hits="{hits}" branch="False" />""" : $"""<line number="{number}" hits="{hits}" branch="True" condition-coverage="{condition}" />""";

    private static Stream S(string text) => new MemoryStream(Encoding.UTF8.GetBytes(text));

    private static CoberturaMerger Merge(params string[] reports)
    {
        var m = new CoberturaMerger(Root);
        foreach (var r in reports) Assert.True(m.Add(S(r)).IsSuccess);
        return m;
    }

    [Fact]
    public void Two_reports_overlapping_on_a_file_keep_the_highest_hits_per_line()
    {
        var first = Report("<source>/ws/src/</source>", Class("App/A.cs", Line(3, 0) + Line(4, 2) + Line(9, 0)));
        var second = Report("<source>/ws/src/</source>", Class("App/A.cs", Line(3, 5) + Line(4, 1) + Line(12, 0)) + Class("App/B.cs", Line(1, 1)));
        var m = Merge(first, second);

        var files = m.Build();
        Assert.Equal(2, m.Reports);
        Assert.Equal(["src/App/A.cs", "src/App/B.cs"], files.Select(f => f.Path));
        Assert.Equal([new LineHit(3, 5), new LineHit(4, 2), new LineHit(9, 0), new LineHit(12, 0)], files[0].Lines);
        Assert.Empty(files[0].Branches);
    }

    [Fact]
    public void Branch_conditions_merge_to_the_best_covered_count_per_line()
    {
        var first = Report("<source>/ws/</source>", Class("A.cs", Line(7, 1, "50% (1/2)") + Line(8, 0, "0% (0/4)")));
        var second = Report("<source>/ws/</source>", Class("A.cs", Line(7, 1, "100% (2/2)") + Line(8, 3, "25% (1/4)")));
        var file = Assert.Single(Merge(first, second).Build());
        Assert.Equal([new BranchPoint(7, 2, 2), new BranchPoint(8, 1, 4)], file.Branches);
    }

    [Theory]
    [InlineData("50% (1/2)", 1, 2)]
    [InlineData("100% (4/4)", 4, 4)]
    [InlineData("(9/4)", 4, 4)]
    public void A_condition_is_read_from_its_parentheses(string text, int covered, int total) =>
        Assert.Equal((covered, total), CoberturaMerger.ParseCondition(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("50%")]
    [InlineData("(a/b)")]
    [InlineData("(1/0)")]
    public void A_condition_that_is_not_one_gives_nothing(string? text) => Assert.Null(CoberturaMerger.ParseCondition(text));

    [Fact]
    public void Absolute_and_source_relative_filenames_name_the_same_file()
    {
        var relative = Report("<source>/ws/src/</source>", Class("App/A.cs", Line(1, 0)));
        var absolute = Report("", Class("/ws/src/App/A.cs", Line(1, 4) + Line(2, 0)));
        var file = Assert.Single(Merge(relative, absolute).Build());
        Assert.Equal("src/App/A.cs", file.Path);
        Assert.Equal([new LineHit(1, 4), new LineHit(2, 0)], file.Lines);
    }

    [Fact]
    public void Files_outside_the_workspace_are_dropped()
    {
        var report = Report("<source>/usr/share/dotnet/</source><source>/ws/src/</source>",
            Class("/other/Shared.cs", Line(1, 1)) + Class("../../etc/X.cs", Line(1, 1)) + Class("/ws-sibling/A.cs", Line(1, 1)) + Class("App/A.cs", Line(1, 1)));
        var m = Merge(report);
        Assert.Equal(["src/App/A.cs"], m.Build().Select(f => f.Path));
        Assert.Equal(3, m.DroppedClasses);
    }

    [Fact]
    public void A_relative_name_goes_to_the_source_root_where_the_file_exists()
    {
        var report = Report("<source>/ws/a/</source><source>/ws/b/</source>", Class("X.cs", Line(1, 1)));
        var withProbe = new CoberturaMerger(Root, full => full == "/ws/b/X.cs");
        Assert.True(withProbe.Add(S(report)).IsSuccess);
        Assert.Equal("b/X.cs", Assert.Single(withProbe.Build()).Path);
        // Without knowledge of the disk the first root inside the workspace is taken.
        Assert.Equal("a/X.cs", Assert.Single(Merge(report).Build()).Path);
    }

    [Theory]
    [InlineData("src/App/obj/Debug/net10.0/Gen.cs")]
    [InlineData("src/App/Regex.g.cs")]
    [InlineData("src/App/Form1.Designer.cs")]
    [InlineData("obj/X.cs")]
    public void Generated_files_are_excluded_by_the_shared_rule(string filename)
    {
        Assert.True(GeneratedCode.IsGenerated(filename));
        Assert.Empty(Merge(Report("<source>/ws/</source>", Class(filename, Line(1, 1)))).Build());
    }

    [Fact]
    public void Hand_written_files_are_not_generated()
    {
        Assert.False(GeneratedCode.IsGenerated("src/App/Objects/Binary.cs"));
        Assert.False(GeneratedCode.IsGenerated("/ws/src/App/Designer.cs"));
    }

    [Fact]
    public void Malformed_xml_fails_and_keeps_nothing_of_that_report()
    {
        var m = new CoberturaMerger(Root);
        Assert.True(m.Add(S(Report("<source>/ws/</source>", Class("A.cs", Line(1, 1))))).IsSuccess);
        var broken = Report("<source>/ws/</source>", Class("B.cs", Line(1, 1))).Replace("</coverage>", "<oops>");
        var r = m.Add(S(broken), name: "bad.xml");
        Assert.Equal("coverage.invalid_report", r.Error!.Code);
        Assert.Contains("bad.xml", r.Error.Message);
        Assert.Equal(["A.cs"], m.Build().Select(f => f.Path));
        Assert.Equal(1, m.Reports);
    }

    [Fact]
    public void Something_that_is_not_cobertura_is_refused()
    {
        var m = new CoberturaMerger(Root);
        Assert.Equal("coverage.invalid_report", m.Add(S("<html><body/></html>")).Error!.Code);
        Assert.Equal("coverage.invalid_report", m.Add(S("")).Error!.Code);
    }

    [Fact]
    public void An_oversized_report_is_refused_before_it_is_read()
    {
        var r = new CoberturaMerger(Root).Add(new ThrowingStream(), CoberturaMerger.MaxReportBytes + 1, "huge.xml");
        Assert.Equal("coverage.report_too_large", r.Error!.Code);
        Assert.Contains("huge.xml", r.Error.Message);
    }

    [Fact]
    public void A_dtd_is_refused()
    {
        const string xml = """
            <?xml version="1.0"?>
            <!DOCTYPE coverage [<!ENTITY x SYSTEM "file:///etc/passwd">]>
            <coverage><sources><source>&x;</source></sources></coverage>
            """;
        Assert.Equal("coverage.invalid_report", new CoberturaMerger(Root).Add(S(xml)).Error!.Code);
    }

    [Fact]
    public void Odd_line_numbers_and_hit_counts_do_not_break_the_reader()
    {
        var lines = Line(0, 1) + """<line number="x" hits="1" />""" + """<line number="5" hits="99999999999" />""" + """<line number="6" hits="-1" />""" + """<line number="7" />""";
        var file = Assert.Single(Merge(Report("<source>/ws/</source>", Class("A.cs", lines))).Build());
        Assert.Equal([new LineHit(5, int.MaxValue), new LineHit(6, 0), new LineHit(7, 0)], file.Lines);
    }

    [Fact]
    public void Every_source_root_is_read_not_only_every_second()
    {
        var report = Report("<source>/x/</source><source>/y/</source><source>/ws/</source>", Class("A.cs", Line(1, 1)));
        Assert.Equal("A.cs", Assert.Single(Merge(report).Build()).Path);
    }

    private sealed class ThrowingStream : MemoryStream
    {
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("must not be read");
        public override int Read(Span<byte> buffer) => throw new InvalidOperationException("must not be read");
    }
}

public class CoverageSerializerTests
{
    internal static CoverageData Sample(DateTimeOffset? at = null, params CoverageFile[] files) =>
        new(at ?? new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero), "tests/T", "Name~X", "coverlet", "1.2.3",
            new CoverageTestOutcome(false, false, 9, 1, 2, 12), files);

    internal static CoverageFile File(string path, string project, string text, LineHit[] lines, params BranchPoint[] branches) =>
        new(path, project, new SourceStamp(text.Length, 1, text), lines, branches);

    [Fact]
    public void The_stored_result_survives_a_round_trip()
    {
        var data = Sample(null,
            File("src/A/A.cs", "src/A/A.csproj", "a", [new LineHit(3, 5), new LineHit(4, 0)], new BranchPoint(3, 1, 2)),
            File("src/A/Ż ó.cs", "", "b", [new LineHit(1, int.MaxValue)]));
        var back = CoverageSerializer.Deserialize(CoverageSerializer.Serialize(data)).Value;

        Assert.Equal(data.MeasuredAt, back.MeasuredAt);
        Assert.Equal((data.Project, data.Filter, data.Collector, data.ToolVersion, data.Tests), (back.Project, back.Filter, back.Collector, back.ToolVersion, back.Tests));
        Assert.Equal(data.Files.Select(f => (f.Path, f.Project, f.Stamp)), back.Files.Select(f => (f.Path, f.Project, f.Stamp)));
        Assert.Equal(data.Files[0].Lines, back.Files[0].Lines);
        Assert.Equal(data.Files[0].Branches, back.Files[0].Branches);
        Assert.Equal(data.Files[1].Lines, back.Files[1].Lines);
    }

    [Fact]
    public void Null_project_and_filter_stay_null()
    {
        var back = CoverageSerializer.Deserialize(CoverageSerializer.Serialize(Sample() with { Project = null, Filter = null })).Value;
        Assert.Null(back.Project);
        Assert.Null(back.Filter);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"version":1}""")]
    [InlineData("""{"version":1,"tool":"x","measuredAt":"never","project":null,"filter":null,"collector":"c","tests":{"succeeded":true,"timedOut":false,"passed":1,"failed":0,"skipped":0,"total":1},"files":[]}""")]
    [InlineData("""{"version":1,"tool":"x","measuredAt":"2026-12-21T10:00:00+00:00","project":null,"filter":null,"collector":"c","tests":{"succeeded":true,"timedOut":false,"passed":1,"failed":0,"skipped":0,"total":1},"files":[{"path":"a.cs","project":"","length":1,"modified":1,"hash":"h","lines":[1],"branches":[]}]}""")]
    public void A_damaged_stored_result_is_an_error_that_says_to_measure_again(string text)
    {
        var r = CoverageSerializer.Deserialize(text);
        Assert.Equal("coverage.store_invalid", r.Error!.Code);
        Assert.Contains("coverage_run", r.Error.Message);
    }

    [Fact]
    public void A_newer_format_is_not_guessed_at()
    {
        var r = CoverageSerializer.Deserialize(CoverageSerializer.Serialize(Sample()).Replace("\"version\":1", "\"version\":2"));
        Assert.Equal("coverage.store_version", r.Error!.Code);
    }
}

public class CoverageAnalysisTests
{
    [Theory]
    [InlineData(new[] { 115, 116, 117, 152 }, new int[0], "115-117, 152")]
    [InlineData(new[] { 5 }, new int[0], "5")]
    [InlineData(new int[0], new int[0], "")]
    [InlineData(new[] { 10, 12, 13, 18 }, new int[0], "10-18")]            // blank lines and braces in between do not split a range
    [InlineData(new[] { 10, 12, 13, 18 }, new[] { 11, 15 }, "10, 12-13, 18")]  // a covered line does
    [InlineData(new[] { 10, 17 }, new int[0], "10, 17")]                   // too far apart to be one place
    [InlineData(new[] { 3, 1, 2, 2 }, new[] { 9 }, "1-3")]
    public void Lines_are_compressed_into_ranges(int[] selected, int[] breakers, string expected) =>
        Assert.Equal(expected, CoverageAnalysis.Ranges(selected, breakers));

    [Fact]
    public void A_cap_on_ranges_says_how_many_were_left_out() =>
        Assert.Equal("1, 20, ... (2 more range(s))", CoverageAnalysis.Ranges([1, 20, 40, 60], maxRanges: 2));

    [Theory]
    [InlineData(0, 0, "n/a")]
    [InlineData(1, 3, "33.3%")]
    [InlineData(2, 3, "66.6%")]
    [InlineData(999, 1000, "99.9%")]
    [InlineData(9999, 10000, "99.9%")]   // never rounded up to a 100% that is not true
    [InlineData(5, 5, "100.0%")]
    public void Percentages_never_overstate(int covered, int total, string expected) => Assert.Equal(expected, CoverageCount.Percent(covered, total));

    [Fact]
    public void Summary_totals_groups_by_project_and_ranks_files_by_uncovered_lines()
    {
        var now = new DateTimeOffset(2026, 12, 21, 10, 5, 0, TimeSpan.Zero);
        var data = CoverageSerializerTests.Sample(now.AddMinutes(-5),
            CoverageSerializerTests.File("src/A/One.cs", "src/A/A.csproj", "1", [new LineHit(1, 1), new LineHit(2, 0)], new BranchPoint(1, 1, 2)),
            CoverageSerializerTests.File("src/A/Two.cs", "src/A/A.csproj", "2", [new LineHit(1, 0), new LineHit(2, 0), new LineHit(3, 0)]),
            CoverageSerializerTests.File("src/B/Full.cs", "src/B/B.csproj", "3", [new LineHit(1, 7)], new BranchPoint(1, 2, 2)));

        var s = CoverageAnalysis.Summarize(data, data.Files, null, now, f => f.Path.EndsWith("Two.cs") ? SourceState.Changed : SourceState.Unchanged, top: 1);

        Assert.Equal(new CoverageCount(2, 6, 3, 4), s.Total);
        Assert.Equal(3, s.Files);
        Assert.Equal(1, s.ChangedFiles);
        Assert.Equal(TimeSpan.FromMinutes(5), s.Run.Age);
        Assert.Equal([new ProjectCoverage("src/A/A.csproj", 2, new CoverageCount(1, 5, 1, 2)), new ProjectCoverage("src/B/B.csproj", 1, new CoverageCount(1, 1, 2, 2))], s.Projects);
        var top = Assert.Single(s.TopFiles);
        Assert.Equal(("src/A/Two.cs", 3, SourceState.Changed), (top.Path, top.Count.UncoveredLines, top.State));
        Assert.Equal(1, s.OmittedFiles);   // One.cs has a gap too; Full.cs has none and is not counted
    }

    [Theory]
    [InlineData(20, "just now")]
    [InlineData(60, "1 minute ago")]
    [InlineData(3 * 3600, "3 hours ago")]
    [InlineData(2 * 86400 + 5, "2 days ago")]
    public void Age_is_said_in_words(int seconds, string expected) => Assert.Equal(expected, CoverageAnalysis.Age(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Gaps_name_members_by_their_qualified_name_and_count_only_their_own_lines()
    {
        // namespace N { class C(…) {  field 3;  M() 5-9;  P 11;  class Inner { X() 14-16 }  } }
        OutlineNode[] outline =
        [
            new("N", "Namespace", 1, [
                new("C", "Class", 2, [
                    new("_f", "Field", 3, [], 3),
                    new("M(int)", "Method", 5, [], 9),
                    new("P", "Property", 11, [], 11),
                    new("Inner", "Class", 13, [new("X()", "Method", 14, [], 16)], 17),
                    new("Done()", "Method", 19, [], 20),
                ], 21),
            ], 22),
        ];
        var file = CoverageSerializerTests.File("src/C.cs", "", "c",
            [new LineHit(2, 0), new LineHit(3, 0), new LineHit(5, 1), new LineHit(6, 0), new LineHit(7, 0), new LineHit(11, 1), new LineHit(14, 0), new LineHit(15, 0), new LineHit(19, 4), new LineHit(20, 4)],
            new BranchPoint(11, 1, 2), new BranchPoint(19, 2, 2));

        var gaps = CoverageGaps.Find(file, outline).OrderBy(g => g.StartLine).ThenBy(g => g.Kind).ToList();

        Assert.Equal(
        [
            new CoverageGap("src/C.cs", "N.C", "Type", 2, 21, 2, 2, 0),            // primary constructor and field initializer, not the members
            new CoverageGap("src/C.cs", "N.C.M(int)", "Method", 5, 9, 3, 2, 0),
            new CoverageGap("src/C.cs", "N.C.P", "Property", 11, 11, 1, 0, 1),      // executed, but one branch never taken
            new CoverageGap("src/C.cs", "N.C.Inner.X()", "Method", 14, 16, 2, 2, 0),
        ], gaps);
    }

    [Fact]
    public void An_outline_without_end_lines_gives_no_gaps_rather_than_wrong_ones()
    {
        var file = CoverageSerializerTests.File("a.cs", "", "a", [new LineHit(5, 0)]);
        Assert.Empty(CoverageGaps.Find(file, [new OutlineNode("C", "Class", 1, [new OutlineNode("M()", "Method", 4, [])])]));
    }
}

/// <summary>Reading the changed lines (new-file side) out of literal unified diffs.</summary>
public class ChangedLinesTests
{
    [Fact]
    public void Added_lines_of_a_zero_context_diff()
    {
        const string diff = """
            diff --git a/src/A.cs b/src/A.cs
            index 1111111..2222222 100644
            --- a/src/A.cs
            +++ b/src/A.cs
            @@ -10,0 +11,3 @@ class A
            +one
            +two
            +three
            @@ -30 +34 @@
            -old
            +new
            @@ -40,2 +43,0 @@
            -gone
            -gone too
            """;
        var f = Assert.Single(ChangedLines.Parse(diff));
        Assert.Equal(("src/A.cs", false), (f.Path, f.IsNew));
        Assert.Equal([11, 12, 13, 34], f.Lines);
    }

    [Fact]
    public void A_modified_hunk_with_context_counts_only_the_plus_lines()
    {
        const string diff = """
            diff --git a/A.cs b/A.cs
            --- a/A.cs
            +++ b/A.cs
            @@ -5,6 +5,7 @@
             ctx
            -removed
            +added 6
            +added 7
             ctx
             ctx
            -removed
            +added 10
             ctx
            """;
        Assert.Equal([6, 7, 10], Assert.Single(ChangedLines.Parse(diff)).Lines);
    }

    [Fact]
    public void A_renamed_file_counts_under_its_new_name()
    {
        const string diff = """
            diff --git a/src/Old.cs b/src/New.cs
            similarity index 90%
            rename from src/Old.cs
            rename to src/New.cs
            index 1111111..2222222 100644
            --- a/src/Old.cs
            +++ b/src/New.cs
            @@ -3 +3 @@
            -class Old
            +class New
            diff --git a/src/Moved.cs b/src/Elsewhere.cs
            similarity index 100%
            rename from src/Moved.cs
            rename to src/Elsewhere.cs
            """;
        var f = Assert.Single(ChangedLines.Parse(diff));   // a pure rename changes no line
        Assert.Equal("src/New.cs", f.Path);
        Assert.Equal([3], f.Lines);
    }

    [Fact]
    public void A_deleted_file_gives_nothing_even_when_its_text_looks_like_headers()
    {
        const string diff = """
            diff --git a/Gone.cs b/Gone.cs
            deleted file mode 100644
            --- a/Gone.cs
            +++ /dev/null
            @@ -1,3 +0,0 @@
            -first
            --- looks like a header
            -+++ b/Fake.cs
            diff --git a/Kept.cs b/Kept.cs
            --- a/Kept.cs
            +++ b/Kept.cs
            @@ -1 +1 @@
            -a
            +b
            """;
        Assert.Equal(["Kept.cs"], ChangedLines.Parse(diff).Select(f => f.Path));
    }

    [Fact]
    public void A_new_file_is_new_with_every_line()
    {
        const string diff = """
            diff --git a/src/Fresh.cs b/src/Fresh.cs
            new file mode 100644
            index 0000000..3333333
            --- /dev/null
            +++ b/src/Fresh.cs
            @@ -0,0 +1,3 @@
            +class Fresh
            +{
            +}
            """;
        var f = Assert.Single(ChangedLines.Parse(diff));
        Assert.True(f.IsNew);
        Assert.Equal([1, 2, 3], f.Lines);
    }

    [Fact]
    public void The_no_newline_marker_is_not_a_line()
    {
        const string diff = """
            diff --git a/A.cs b/A.cs
            --- a/A.cs
            +++ b/A.cs
            @@ -2,2 +2,2 @@
             same
            -last
            \ No newline at end of file
            +last changed
            \ No newline at end of file
            diff --git a/B.cs b/B.cs
            --- a/B.cs
            +++ b/B.cs
            @@ -1 +1,2 @@
             x
            +y
            """;
        var files = ChangedLines.Parse(diff);
        Assert.Equal([("A.cs", 3), ("B.cs", 2)], files.Select(f => (f.Path, f.Lines.Single())));
    }

    [Fact]
    public void Added_text_that_looks_like_a_header_stays_text()
    {
        const string diff = "diff --git a/A.cs b/A.cs\n--- a/A.cs\n+++ b/A.cs\n@@ -1,0 +2,3 @@\n+++ b/Other.cs\n+@@ -1 +1 @@\n+diff --git a/x b/x\n";
        var f = Assert.Single(ChangedLines.Parse(diff));
        Assert.Equal("A.cs", f.Path);
        Assert.Equal([2, 3, 4], f.Lines);
    }

    [Fact]
    public void Quoted_paths_and_windows_line_ends_are_understood()
    {
        const string diff = "diff --git \"a/src/\\305\\273 x.cs\" \"b/src/\\305\\273 x.cs\"\r\n--- \"a/src/\\305\\273 x.cs\"\r\n+++ \"b/src/\\305\\273 x.cs\"\r\n@@ -1 +1 @@\r\n-a\r\n+b\r\n";
        Assert.Equal("src/Ż x.cs", Assert.Single(ChangedLines.Parse(diff)).Path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Binary files a/x.png and b/x.png differ")]
    [InlineData("just some text\n@@ nonsense @@\n+++ \n")]
    public void Text_that_is_no_diff_gives_nothing(string? text) => Assert.Empty(ChangedLines.Parse(text));
}

public class CoverageHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Shell(Func<ShellRequest, CancellationToken, ShellResult> script) : IShellRunner
    {
        public List<ShellRequest> Ran { get; } = [];
        public Task<Result<ShellResult>> RunAsync(ShellRequest r, CancellationToken ct)
        {
            Ran.Add(r);
            return Task.FromResult(Result<ShellResult>.Ok(script(r, ct)));
        }
    }

    private sealed class Policy(Func<string, CommandDecision>? decide = null) : ICommandPolicy
    {
        public List<string> Asked { get; } = [];
        public CommandEvaluation Evaluate(string command) { Asked.Add(command); return new(decide?.Invoke(command) ?? CommandDecision.Allow, "not allowed here"); }
    }

    private sealed class Fs(Dictionary<string, string> files) : IFileSystem
    {
        public Task<Result<FileContent>> ReadAsync(string path, int? o, int? m, CancellationToken ct) =>
            Task.FromResult(files.TryGetValue(path, out var t) ? Result<FileContent>.Ok(new FileContent(path, t, 1, false)) : Result<FileContent>.Fail("path.not_found", path));
        public Task<Result<PathKind>> ExistsAsync(string path, CancellationToken ct) => Task.FromResult(Result<PathKind>.Ok(files.ContainsKey(path) ? PathKind.File : PathKind.Missing));
        public Task<Result<IReadOnlyList<GlobMatch>>> GlobAsync(string pattern, CancellationToken ct) =>
            Task.FromResult(Result<IReadOnlyList<GlobMatch>>.Ok(files.Keys.Where(k => k.EndsWith(".csproj")).Select(k => new GlobMatch(k)).ToList()));
        public Task<Result<FileDiff>> PreviewWriteAsync(string path, string t, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result> WriteAsync(string path, string t, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<FileDiff>> PreviewEditAsync(string p, string o, string n, bool a, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<FileDiff>> EditAsync(string p, string o, string n, bool a, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<GrepMatch>>> GrepAsync(GrepOptions o, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Checkpoints(params Checkpoint[] list) : ICheckpointService
    {
        public string Diff { get; set; } = "";
        public Error? DiffError { get; set; }
        public List<string> Calls { get; } = [];
        public Task<Result<Checkpoint>> CreateAsync(string label, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<Checkpoint>>> ListAsync(CancellationToken ct) => Task.FromResult(Result<IReadOnlyList<Checkpoint>>.Ok(list));
        public Task<Result<RestoreReport>> RestoreAsync(string checkpointId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<string>> DiffWorkingTreeAsync(string baseRef, string? pathPattern, CancellationToken ct) { Calls.Add($"ref {baseRef} {pathPattern}"); return Answer(); }
        public Task<Result<string>> DiffSinceCheckpointAsync(string checkpointId, string? pathPattern, CancellationToken ct) { Calls.Add($"checkpoint {checkpointId} {pathPattern}"); return Answer(); }
        private Task<Result<string>> Answer() => Task.FromResult(DiffError is null ? Result<string>.Ok(Diff) : Result<string>.Fail(DiffError));
    }

    private sealed class Nav(Func<string, Result<IReadOnlyList<OutlineNode>>> outline) : ICodeNavigation
    {
        public List<string> Asked { get; } = [];
        public Task<Result<IReadOnlyList<OutlineNode>>> GetOutlineAsync(string path, CancellationToken ct) { Asked.Add(path); return Task.FromResult(outline(path)); }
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

    private static Dictionary<string, string> Repo(string collector = "coverlet.collector") => new()
    {
        ["src/App/App.csproj"] = "<Project/>",
        ["tests/App.Tests/App.Tests.csproj"] = $"<Project><PackageReference Include=\"xunit\"/><PackageReference Include=\"{collector}\"/></Project>",
    };

    private static FakeCoverageStore Store()
    {
        var store = new FakeCoverageStore("/ws");
        store.Sources["src/App/A.cs"] = "a v1";
        store.Sources["src/App/B.cs"] = "b v1";
        store.Sources["tests/App.Tests/ATests.cs"] = "t v1";
        return store;
    }

    private static string TwoFileReport() => CoberturaMergerTests.Report("<source>/ws/</source>",
        CoberturaMergerTests.Class("src/App/A.cs", CoberturaMergerTests.Line(1, 1) + CoberturaMergerTests.Line(2, 0, "50% (1/2)") + CoberturaMergerTests.Line(3, 0))
        + CoberturaMergerTests.Class("src/App/B.cs", CoberturaMergerTests.Line(1, 3))
        + CoberturaMergerTests.Class("tests/App.Tests/ATests.cs", CoberturaMergerTests.Line(1, 1))
        + CoberturaMergerTests.Class("src/App/Deleted.cs", CoberturaMergerTests.Line(1, 1))
        + CoberturaMergerTests.Class("/usr/lib/Sdk.cs", CoberturaMergerTests.Line(1, 1)));

    private static CoverageRunHandler RunHandler(Shell shell, FakeCoverageStore store, Policy? policy = null, Dictionary<string, string>? repo = null, AssSettings? settings = null) =>
        new(new CommandExecutor(shell, policy ?? new Policy(), new FakeSettings(settings ?? new AssSettings())), new Fs(repo ?? Repo()), store, new Clock(Now));

    // ---- coverage_run ----

    [Fact]
    public async Task Run_passes_the_collector_switch_and_a_results_directory_and_stores_the_merged_result()
    {
        var store = Store();
        var shell = new Shell((_, _) => { store.Raw.Add(("x/coverage.cobertura.xml", TwoFileReport())); return new ShellResult(0, Passed, false, false, TimeSpan.Zero); });
        var policy = new Policy();

        var r = await RunHandler(shell, store, policy).Handle(new CoverageRunQuery("tests/App.Tests", "Name~A"), default);

        Assert.True(r.IsSuccess);
        var request = Assert.Single(shell.Ran);
        Assert.Equal("dotnet test tests/App.Tests --nologo --filter \"Name~A\" --collect:\"XPlat Code Coverage\" --results-directory \".ass/coverage/run-1\"", request.Command);
        Assert.Equal(TimeSpan.FromMinutes(2), request.Timeout);
        // The policy is asked about exactly the command run_tests would run.
        Assert.Equal(["dotnet test tests/App.Tests --nologo --filter \"Name~A\""], policy.Asked);
        Assert.Equal(store.Begun, store.Ended);   // raw output deleted

        Assert.True(r.Value.Tests.Succeeded);
        Assert.Equal(1, r.Value.Reports);
        var summary = r.Value.Coverage!;
        Assert.Equal(new CoverageCount(2, 4, 1, 2), summary.Total);
        Assert.Equal([new ProjectCoverage("src/App/App.csproj", 2, new CoverageCount(2, 4, 1, 2))], summary.Projects);
        Assert.Equal(["src/App/A.cs"], summary.TopFiles.Select(f => f.Path));

        var stored = CoverageSerializer.Deserialize(store.Stored).Value;
        Assert.Equal(Now, stored.MeasuredAt);
        Assert.Equal(("tests/App.Tests", "Name~A", "coverlet"), (stored.Project, stored.Filter, stored.Collector));
        Assert.Equal(new CoverageTestOutcome(true, false, 7, 0, 0, 7), stored.Tests);
        // The test project's own file, the file that no longer exists and the SDK file are not part of the result.
        Assert.Equal(["src/App/A.cs", "src/App/B.cs"], stored.Files.Select(f => f.Path));
        Assert.Equal(new SourceStamp(4, 1, "a v1"), stored.Files[0].Stamp);
    }

    [Fact]
    public async Task Run_without_arguments_measures_the_whole_workspace()
    {
        var store = Store();
        var shell = new Shell((_, _) => { store.Raw.Add(("a.cobertura.xml", TwoFileReport())); return new ShellResult(0, Passed, false, false, TimeSpan.Zero); });
        await RunHandler(shell, store).Handle(new CoverageRunQuery(), default);
        Assert.Equal("dotnet test --nologo --collect:\"XPlat Code Coverage\" --results-directory \".ass/coverage/run-1\"", shell.Ran[0].Command);
    }

    [Fact]
    public async Task Failing_tests_are_reported_as_failing_and_recorded_with_the_coverage()
    {
        var store = Store();
        var shell = new Shell((_, _) => { store.Raw.Add(("a.cobertura.xml", TwoFileReport())); return new ShellResult(1, FailedRun, false, false, TimeSpan.Zero); });

        var r = (await RunHandler(shell, store).Handle(new CoverageRunQuery(), default)).Value;

        Assert.False(r.Tests.Succeeded);
        Assert.Equal(1, r.Tests.Tests.Failed);
        Assert.NotNull(r.Coverage);
        Assert.False(r.Coverage!.Run.Tests.Succeeded);
        Assert.Equal(new CoverageTestOutcome(false, false, 6, 1, 0, 7), CoverageSerializer.Deserialize(store.Stored).Value.Tests);
    }

    [Fact]
    public async Task Cancellation_cleans_up_the_partial_output_and_stores_nothing()
    {
        var store = Store();
        using var cts = new CancellationTokenSource();
        var shell = new Shell((_, ct) => { store.Raw.Add(("half.cobertura.xml", "<coverage>")); cts.Cancel(); ct.ThrowIfCancellationRequested(); return null!; });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await RunHandler(shell, store).Handle(new CoverageRunQuery(), cts.Token));

        Assert.Equal([".ass/coverage/run-1"], store.Ended);
        Assert.Null(store.Stored);
    }

    [Fact]
    public async Task A_failed_build_leaves_the_previous_result_alone()
    {
        var store = Store();
        store.Stored = "previous";
        var shell = new Shell((_, _) => new ShellResult(1, "/ws/src/App/A.cs(3,5): error CS1002: ; expected [/ws/src/App/App.csproj]", false, false, TimeSpan.Zero));

        var r = (await RunHandler(shell, store).Handle(new CoverageRunQuery(), default)).Value;

        Assert.True(r.Tests.BuildFailed);
        Assert.Null(r.Coverage);
        Assert.Contains("build failed", r.Note);
        Assert.Equal("previous", store.Stored);
        Assert.Equal(store.Begun, store.Ended);
    }

    [Fact]
    public async Task A_timeout_and_a_missing_collector_each_say_why_there_is_no_coverage()
    {
        var store = Store();
        var timedOut = (await RunHandler(new Shell((_, _) => new ShellResult(-1, "", true, false, TimeSpan.Zero)), store).Handle(new CoverageRunQuery(), default)).Value;
        Assert.Contains("timed out", timedOut.Note);

        var noCollector = (await RunHandler(new Shell((_, _) => new ShellResult(0, "Data collection : Unable to find a datacollector with friendly name 'XPlat Code Coverage'.\n" + Passed, false, false, TimeSpan.Zero)), store)
            .Handle(new CoverageRunQuery(), default)).Value;
        Assert.Contains("coverlet.collector", noCollector.Note);
        Assert.True(noCollector.Tests.Succeeded);
    }

    [Fact]
    public async Task A_command_the_policy_does_not_allow_never_runs()
    {
        var store = Store();
        var shell = new Shell((_, _) => throw new InvalidOperationException("must not run"));
        var r = await RunHandler(shell, store, new Policy(_ => CommandDecision.RequireApproval)).Handle(new CoverageRunQuery(), default);
        Assert.Equal("command.denied", r.Error!.Code);
        Assert.Empty(shell.Ran);
        Assert.Equal(store.Begun, store.Ended);
    }

    [Fact]
    public async Task An_unreadable_report_is_an_error_and_nothing_is_stored()
    {
        var store = Store();
        var shell = new Shell((_, _) => { store.Raw.Add(("bad.cobertura.xml", "<coverage><oops>")); return new ShellResult(0, Passed, false, false, TimeSpan.Zero); });
        var r = await RunHandler(shell, store).Handle(new CoverageRunQuery(), default);
        Assert.Equal("coverage.invalid_report", r.Error!.Code);
        Assert.Null(store.Stored);
        Assert.Equal(store.Begun, store.Ended);
    }

    [Fact]
    public async Task The_microsoft_collector_gets_its_documented_cobertura_switch()
    {
        var store = Store();
        var shell = new Shell((_, _) => { store.Raw.Add(("u_h_2026.cobertura.xml", TwoFileReport())); return new ShellResult(0, Passed, false, false, TimeSpan.Zero); });
        var r = await RunHandler(shell, store, repo: Repo("Microsoft.CodeCoverage")).Handle(new CoverageRunQuery(), default);
        Assert.Contains("--collect:\"Code Coverage;Format=Cobertura\"", shell.Ran[0].Command);
        Assert.Equal("Microsoft.CodeCoverage", r.Value.Coverage!.Run.Collector);
    }

    [Fact]
    public async Task A_collector_named_only_in_a_central_package_file_is_found()
    {
        var store = Store();
        var repo = Repo("xunit.runner.visualstudio");
        repo["Directory.Packages.props"] = "<Project><ItemGroup><PackageVersion Include=\"Microsoft.CodeCoverage\" Version=\"17.14.1\" /></ItemGroup></Project>";
        var shell = new Shell((_, _) => new ShellResult(0, Passed, false, false, TimeSpan.Zero));
        var r = (await RunHandler(shell, store, repo: repo).Handle(new CoverageRunQuery(), default)).Value;
        Assert.Contains("Code Coverage;Format=Cobertura", shell.Ran[0].Command);
        Assert.Contains("No coverage report was produced", r.Note);   // tests ran, nothing was written
    }

    [Fact]
    public async Task The_testing_platform_extension_is_recognised_and_refused_with_advice()
    {
        var store = Store();
        var shell = new Shell((_, _) => throw new InvalidOperationException("must not run"));
        var r = await RunHandler(shell, store, repo: Repo("Microsoft.Testing.Extensions.CodeCoverage")).Handle(new CoverageRunQuery(), default);
        Assert.Equal("coverage.unsupported_collector", r.Error!.Code);
        Assert.Contains("coverlet.collector", r.Error.Message);
        Assert.Empty(store.Begun);
    }

    [Theory]
    [InlineData("coverlet.collector", "Microsoft.CodeCoverage", CoverageCollector.Coverlet)]
    [InlineData("Microsoft.Testing.Extensions.CodeCoverage", "Microsoft.CodeCoverage", CoverageCollector.MicrosoftCodeCoverage)]
    [InlineData("Microsoft.Testing.Extensions.CodeCoverage", "xunit", CoverageCollector.MicrosoftTestingPlatform)]
    [InlineData("xunit", "COVERLET.COLLECTOR", CoverageCollector.Coverlet)]
    [InlineData("xunit", "nunit", CoverageCollector.None)]
    public void The_collector_is_chosen_from_what_the_project_files_name(string a, string b, CoverageCollector expected) =>
        Assert.Equal(expected, CoverageCollectors.Detect([$"<PackageReference Include=\"{a}\"/>", $"<PackageVersion Include=\"{b}\"/>"]));

    [Theory]
    [InlineData("../outside", null)]
    [InlineData("-p:Foo=1", null)]
    [InlineData(null, "a|b")]
    [InlineData(null, "$(x)")]
    public void Run_arguments_are_validated_like_those_of_run_tests(string? project, string? filter) =>
        Assert.Equal(Guard.InvalidCode, new CoverageRunQuery(project, filter).Validate()!.Code);

    // ---- coverage_report ----

    private static (FakeCoverageStore Store, CoverageData Data) Measured(DateTimeOffset? at = null)
    {
        var store = Store();
        store.Sources["src/Lib/C.cs"] = "c v1";
        var data = new CoverageData(at ?? Now.AddMinutes(-3), null, null, "coverlet", "1", new CoverageTestOutcome(true, false, 7, 0, 0, 7),
        [
            new CoverageFile("src/App/A.cs", "src/App/App.csproj", new SourceStamp(4, 1, "a v1"),
                [new LineHit(5, 1), new LineHit(6, 0), new LineHit(7, 0), new LineHit(9, 1), new LineHit(12, 0), new LineHit(30, 0)], [new BranchPoint(5, 1, 2), new BranchPoint(9, 2, 2)]),
            new CoverageFile("src/App/B.cs", "src/App/App.csproj", new SourceStamp(4, 1, "b v1"), [new LineHit(1, 3)], []),
            new CoverageFile("src/Lib/C.cs", "src/Lib/Lib.csproj", new SourceStamp(4, 1, "c v1"), [new LineHit(2, 0), new LineHit(3, 0)], []),
        ]);
        store.Stored = CoverageSerializer.Serialize(data);
        return (store, data);
    }

    private static CoverageReportHandler ReportHandler(FakeCoverageStore store, Nav? nav = null) =>
        new(store, nav ?? new Nav(_ => Result<IReadOnlyList<OutlineNode>>.Ok([])), null, new Clock(Now));

    [Fact]
    public async Task Report_without_a_stored_result_tells_to_run_coverage_first()
    {
        var r = await ReportHandler(Store()).Handle(new CoverageReportQuery(), default);
        Assert.Equal("coverage.no_result", r.Error!.Code);
        Assert.Contains("coverage_run", r.Error.Message);
    }

    [Fact]
    public async Task Summary_states_the_age_and_counts_changed_files()
    {
        var (store, _) = Measured();
        store.Sources["src/Lib/C.cs"] = "c v2";

        var r = (await ReportHandler(store).Handle(new CoverageReportQuery(), default)).Value;

        Assert.Equal(TimeSpan.FromMinutes(3), r.Run.Age);
        var s = r.Summary!;
        Assert.Null(s.Scope);
        Assert.Equal(new CoverageCount(3, 9, 3, 4), s.Total);
        Assert.Equal(1, s.ChangedFiles);
        Assert.Equal([("src/App/A.cs", SourceState.Unchanged), ("src/Lib/C.cs", SourceState.Changed)], s.TopFiles.Select(f => (f.Path, f.State)));
    }

    [Theory]
    [InlineData("src/App", 2)]
    [InlineData("src/App/", 2)]
    [InlineData("./src/Lib", 1)]
    [InlineData("src/Lib/Lib.csproj", 1)]
    [InlineData("src", 3)]
    [InlineData("src/App/A.cs", 1)]
    public async Task A_path_narrows_the_summary_to_a_file_directory_or_project(string path, int files)
    {
        var (store, _) = Measured();
        var r = (await ReportHandler(store).Handle(new CoverageReportQuery(path), default)).Value;
        Assert.Equal(files, r.Summary!.Files);
        Assert.NotNull(r.Summary.Scope);
    }

    [Fact]
    public async Task A_path_that_was_not_measured_is_an_error_not_an_empty_table()
    {
        var (store, _) = Measured();
        var r = await ReportHandler(store).Handle(new CoverageReportQuery("tests/App.Tests"), default);
        Assert.Equal("coverage.not_measured", r.Error!.Code);
        // "src/Ap" is not a directory prefix of "src/App".
        Assert.Equal("coverage.not_measured", (await ReportHandler(store).Handle(new CoverageReportQuery("src/Ap"), default)).Error!.Code);
    }

    private sealed class Root : IWorkspaceRoot
    {
        public string RootPath => "/ws";
        public Result<string> Resolve(string path) =>
            path.Contains("..") ? Result<string>.Fail("path.outside_root", "outside") : path.StartsWith('/') ? path : "/ws/" + path;
        public string ToRelative(string absolutePath) => absolutePath == "/ws" ? "." : absolutePath["/ws/".Length..];
    }

    [Fact]
    public async Task With_a_workspace_root_paths_are_confined_and_may_be_absolute()
    {
        var (store, _) = Measured();
        var handler = new CoverageReportHandler(store, new Nav(_ => Result<IReadOnlyList<OutlineNode>>.Ok([])), new Root(), new Clock(Now));

        Assert.Equal("path.outside_root", (await handler.Handle(new CoverageReportQuery("../elsewhere"), default)).Error!.Code);
        Assert.Equal(2, (await handler.Handle(new CoverageReportQuery("/ws/src/App"), default)).Value.Summary!.Files);
        Assert.Equal(3, (await handler.Handle(new CoverageReportQuery("/ws"), default)).Value.Summary!.Files);
        Assert.Equal("src/App/A.cs", (await handler.Handle(new CoverageReportQuery("/ws/src/App/A.cs", CoverageReportMode.File), default)).Value.File!.Path);
        // A project file that owns no measured file falls back to its directory.
        Assert.Equal(1, (await handler.Handle(new CoverageReportQuery("src/Lib/Other.csproj"), default)).Value.Summary!.Files);
    }

    [Fact]
    public async Task File_mode_lists_uncovered_ranges_and_partial_branches()
    {
        var (store, _) = Measured();
        var f = (await ReportHandler(store).Handle(new CoverageReportQuery("src/App/A.cs", CoverageReportMode.File), default)).Value.File!;
        Assert.Equal(SourceState.Unchanged, f.State);
        Assert.Equal("6-7, 12, 30", f.UncoveredRanges);
        Assert.Equal([new PartialBranch(5, 1, 2)], f.PartialBranches);
        Assert.Equal(new CoverageCount(2, 6, 3, 4), f.Count);
    }

    [Fact]
    public async Task File_mode_withholds_stale_ranges_of_a_changed_file()
    {
        var (store, _) = Measured();
        store.Sources["src/App/A.cs"] = "a v2";
        var f = (await ReportHandler(store).Handle(new CoverageReportQuery("src/App/A.cs", CoverageReportMode.File), default)).Value.File!;
        Assert.Equal(SourceState.Changed, f.State);
        Assert.Equal("", f.UncoveredRanges);
        Assert.Empty(f.PartialBranches);

        store.Sources.Remove("src/App/A.cs");
        Assert.Equal(SourceState.Missing, (await ReportHandler(store).Handle(new CoverageReportQuery("src/App/A.cs", CoverageReportMode.File), default)).Value.File!.State);
    }

    [Fact]
    public async Task File_mode_needs_one_file()
    {
        var (store, _) = Measured();
        Assert.Equal(Guard.InvalidCode, new CoverageReportQuery(null, CoverageReportMode.File).Validate()!.Code);
        Assert.Equal(Guard.InvalidCode, new CoverageReportQuery("a\0b").Validate()!.Code);
        Assert.Equal("coverage.not_a_file", (await ReportHandler(store).Handle(new CoverageReportQuery("src/App", CoverageReportMode.File), default)).Error!.Code);
    }

    [Fact]
    public async Task Gaps_mode_orders_members_by_uncovered_lines_and_skips_changed_and_unreadable_files()
    {
        var (store, data) = Measured();
        store.Sources["src/Extra/Stale.cs"] = "new text";
        store.Sources["src/Extra/Broken.cs"] = "x";
        data = data with
        {
            Files =
            [
                .. data.Files,
                new CoverageFile("src/Extra/Stale.cs", "", new SourceStamp(3, 1, "old"), [new LineHit(1, 0)], []),
                new CoverageFile("src/Extra/Broken.cs", "", new SourceStamp(1, 1, "x"), [new LineHit(1, 0)], []),
            ],
        };
        store.Stored = CoverageSerializer.Serialize(data);
        var nav = new Nav(path => path switch
        {
            "src/App/A.cs" => Result<IReadOnlyList<OutlineNode>>.Ok([new OutlineNode("N", "Namespace", 1, [new OutlineNode("A", "Class", 3, [
                new OutlineNode("First()", "Method", 5, [], 8), new OutlineNode("Second()", "Method", 9, [], 13), new OutlineNode("Third(int)", "Method", 28, [], 31)], 40)], 41)]),
            "src/Lib/C.cs" => Result<IReadOnlyList<OutlineNode>>.Ok([new OutlineNode("C", "Class", 1, [new OutlineNode("Run()", "Method", 2, [], 4)], 5)]),
            _ => Result<IReadOnlyList<OutlineNode>>.Fail("file.not_found", "gone"),
        });

        var g = (await ReportHandler(store, nav).Handle(new CoverageReportQuery(null, CoverageReportMode.Gaps), default)).Value.Gaps!;

        Assert.Equal(
        [
            new CoverageGap("src/App/A.cs", "N.A.First()", "Method", 5, 8, 3, 2, 1),
            new CoverageGap("src/Lib/C.cs", "C.Run()", "Method", 2, 4, 2, 2, 0),
            new CoverageGap("src/App/A.cs", "N.A.Second()", "Method", 9, 13, 2, 1, 0),
            new CoverageGap("src/App/A.cs", "N.A.Third(int)", "Method", 28, 31, 1, 1, 0),
        ], g.Gaps);
        Assert.Equal(["src/Extra/Stale.cs"], g.ChangedFiles);
        Assert.Equal(["src/Extra/Broken.cs"], g.UnreadableFiles);
        Assert.Equal((0, 3, 0), (g.Omitted, g.FilesExamined, g.FilesNotExamined));
        Assert.DoesNotContain("src/App/B.cs", nav.Asked);          // fully covered: not parsed
        Assert.DoesNotContain("src/Extra/Stale.cs", nav.Asked);    // changed: its declarations would not line up
    }

    [Fact]
    public async Task Gaps_mode_is_bounded_and_says_what_it_left_out()
    {
        var store = new FakeCoverageStore("/ws");
        var files = Enumerable.Range(0, CoverageReportHandler.MaxGapFiles + 5).Select(i =>
        {
            store.Sources[$"src/F{i:000}.cs"] = "x";
            return new CoverageFile($"src/F{i:000}.cs", "", new SourceStamp(1, 1, "x"), [new LineHit(2, 0)], []);
        }).ToList();
        store.Stored = CoverageSerializer.Serialize(new CoverageData(Now, null, null, "coverlet", "1", new CoverageTestOutcome(true, false, 1, 0, 0, 1), files));
        var nav = new Nav(_ => Result<IReadOnlyList<OutlineNode>>.Ok([new OutlineNode("C", "Class", 1, [new OutlineNode("M()", "Method", 2, [], 3)], 4)]));

        var g = (await ReportHandler(store, nav).Handle(new CoverageReportQuery("src", CoverageReportMode.Gaps), default)).Value.Gaps!;

        Assert.Equal(CoverageReportHandler.MaxGaps, g.Gaps.Count);
        Assert.Equal(CoverageReportHandler.MaxGapFiles - CoverageReportHandler.MaxGaps, g.Omitted);
        Assert.Equal((CoverageReportHandler.MaxGapFiles, 5), (g.FilesExamined, g.FilesNotExamined));
        Assert.Equal(CoverageReportHandler.MaxGapFiles, nav.Asked.Count);
    }

    // ---- coverage_diff ----

    private const string DiffOfA = """
        diff --git a/src/App/A.cs b/src/App/A.cs
        --- a/src/App/A.cs
        +++ b/src/App/A.cs
        @@ -4,0 +5,4 @@
        +line 5 covered, partial branch
        +line 6 uncovered
        +line 7 uncovered
        +line 8 is a comment
        @@ -20 +30 @@
        -old
        +line 30 uncovered
        diff --git a/src/Lib/C.cs b/src/Lib/C.cs
        --- a/src/Lib/C.cs
        +++ b/src/Lib/C.cs
        @@ -1 +1 @@
        -// old comment
        +// new comment
        diff --git a/tests/App.Tests/ATests.cs b/tests/App.Tests/ATests.cs
        --- a/tests/App.Tests/ATests.cs
        +++ b/tests/App.Tests/ATests.cs
        @@ -1 +1 @@
        -a
        +b
        diff --git a/src/App/Regex.g.cs b/src/App/Regex.g.cs
        --- a/src/App/Regex.g.cs
        +++ b/src/App/Regex.g.cs
        @@ -1 +1 @@
        -a
        +b
        diff --git a/README.md b/README.md
        --- a/README.md
        +++ b/README.md
        @@ -1 +1 @@
        -a
        +b
        """;

    [Fact]
    public async Task Diff_counts_only_coverable_changed_lines_and_lists_the_uncovered_ranges()
    {
        var (store, _) = Measured();
        var checkpoints = new Checkpoints { Diff = DiffOfA };

        var r = (await new CoverageDiffHandler(store, checkpoints, new Clock(Now)).Handle(new CoverageDiffQuery(), default)).Value;

        Assert.Equal(["ref HEAD *.cs"], checkpoints.Calls);
        Assert.Equal("HEAD (uncommitted changes)", r.Base);
        Assert.Equal((1, 4), (r.Covered, r.Coverable));   // lines 5, 6, 7, 30 are coverable; line 8 counts neither way
        Assert.Equal(
        [
            ("src/App/A.cs", 5, 4, 1, "6-7, 30"),
            ("src/Lib/C.cs", 1, 0, 0, ""),
        ], r.Files.Select(f => (f.Path, f.ChangedLines, f.Coverable, f.Covered, f.UncoveredRanges)));
        Assert.Equal([new PartialBranch(5, 1, 2)], r.Files[0].PartialBranches);
        Assert.Equal(["tests/App.Tests/ATests.cs"], r.NotMeasured);
        Assert.Equal(2, r.Ignored);   // the generated file and the non-C# file
        Assert.Equal(0, r.StaleFiles);
    }

    [Fact]
    public async Task Files_changed_after_the_measurement_are_flagged_and_kept_out_of_the_total()
    {
        var (store, _) = Measured();
        store.Sources["src/App/A.cs"] = "a v2";
        var r = (await new CoverageDiffHandler(store, new Checkpoints { Diff = DiffOfA }, new Clock(Now)).Handle(new CoverageDiffQuery("head"), default)).Value;

        Assert.Equal(1, r.StaleFiles);
        Assert.Equal((0, 0), (r.Covered, r.Coverable));
        var a = r.Files.Single(f => f.Path == "src/App/A.cs");
        Assert.Equal((SourceState.Changed, 0, ""), (a.State, a.Coverable, a.UncoveredRanges));
    }

    [Fact]
    public async Task Base_checkpoint_uses_the_newest_checkpoint_and_a_ref_is_passed_through()
    {
        var (store, _) = Measured();
        var checkpoints = new Checkpoints(new Checkpoint("20261221T115900000-abc123", "before turn 4", Now), new Checkpoint("20261221T100000000-000000", "older", Now)) { Diff = DiffOfA };
        var handler = new CoverageDiffHandler(store, checkpoints, new Clock(Now));

        var fromCheckpoint = (await handler.Handle(new CoverageDiffQuery("checkpoint"), default)).Value;
        var fromBranch = (await handler.Handle(new CoverageDiffQuery(" main "), default)).Value;

        Assert.Equal(["checkpoint 20261221T115900000-abc123 *.cs", "ref main *.cs"], checkpoints.Calls);
        Assert.Contains("before turn 4", fromCheckpoint.Base);
        Assert.Equal("main", fromBranch.Base);
    }

    [Fact]
    public async Task Diff_errors_are_clear()
    {
        var (store, _) = Measured();
        Assert.Equal("coverage.no_checkpoint", (await new CoverageDiffHandler(store, new Checkpoints(), new Clock(Now)).Handle(new CoverageDiffQuery("checkpoint"), default)).Error!.Code);
        Assert.Equal("git.base_not_found", (await new CoverageDiffHandler(store, new Checkpoints { DiffError = Error.Of("git.base_not_found", "x") }, new Clock(Now)).Handle(new CoverageDiffQuery("nope"), default)).Error!.Code);
        Assert.Equal("coverage.no_result", (await new CoverageDiffHandler(Store(), new Checkpoints(), new Clock(Now)).Handle(new CoverageDiffQuery(), default)).Error!.Code);
    }

    [Theory]
    [InlineData("--output=/etc/x")]
    [InlineData("-x")]
    [InlineData("a b")]
    [InlineData("HEAD~1..main")]
    [InlineData("x:y")]
    public void A_base_that_git_could_read_as_something_else_is_rejected(string value) =>
        Assert.Equal(Guard.InvalidCode, new CoverageDiffQuery(value).Validate()!.Code);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("head")]
    [InlineData("checkpoint")]
    [InlineData("feature/x")]
    [InlineData("1a2b3c4")]
    public void Ordinary_bases_are_accepted(string? value) => Assert.Null(new CoverageDiffQuery(value).Validate());

    [Fact]
    public async Task The_default_checkpoint_port_says_it_cannot_diff()
    {
        ICheckpointService port = new FakeCheckpoints();
        Assert.Equal("checkpoint.diff_unsupported", (await port.DiffWorkingTreeAsync("HEAD", null, default)).Error!.Code);
        Assert.Equal("checkpoint.diff_unsupported", (await port.DiffSinceCheckpointAsync("c1", null, default)).Error!.Code);
    }
}
