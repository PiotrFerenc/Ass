using System.Diagnostics;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Spectre.Console;

namespace Ass.Cli.Tests.Ui;

/// <summary>What counts as a diff line, changed words, syntax colours and the list of files.</summary>
public class DiffRenderingTests
{
    private static string Bg(Color c) => $"48;2;{c.R};{c.G};{c.B}";
    private static string Fg(Color c) => $"38;2;{c.R};{c.G};{c.B}";

    private static string Ansi(string diff, Theme theme, int width = 100)
    {
        var sw = new StringWriter();
        var c = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, ColorSystem = ColorSystemSupport.TrueColor, Out = new AnsiConsoleOutput(sw), Interactive = InteractionSupport.No,
        });
        c.Profile.Width = width;
        new DiffRenderer(c, theme).Render(diff);
        return sw.ToString();
    }

    private static List<(DiffLineKind Kind, string Line, string? Path)> Scan(string text)
    {
        var lines = new List<(DiffLineKind, string, string?)>();
        var s = new DiffScanner(text);
        while (s.MoveNext()) lines.Add((s.Kind, s.Line.ToString(), s.Path));
        return lines;
    }

    [Fact]
    public void Only_lines_counted_by_a_hunk_header_are_changes()
    {
        var kinds = Scan("- a list\n@@ -99999999999999 +1 @@\ndiff --git a/x.cs b/y.cs\nsimilarity index 90%\nrename from x.cs\n--- a/x.cs\n+++ b/y.cs\n@@ -1,3 +1,2 @@\n one\n\n--- gone\n\\ No newline at end of file\n+ outside").Select(l => l.Kind);
        Assert.Equal([DiffLineKind.Text, DiffLineKind.Text, DiffLineKind.Header, DiffLineKind.Meta, DiffLineKind.Meta, DiffLineKind.Header, DiffLineKind.Header, DiffLineKind.Hunk,
            DiffLineKind.Context, DiffLineKind.Context, DiffLineKind.Removed, DiffLineKind.NoNewline, DiffLineKind.Text], kinds);
    }

    [Fact]
    public void A_diff_cut_inside_a_hunk_ends_there()
    {
        var lines = Scan("@@ -1,9 +1,9 @@\n+a\n[output truncated: 5 more characters omitted]\n\n--- a/f\n+++ b/f\n@@ -1 +1 @@\n-x\n+y");
        Assert.Equal([DiffLineKind.Hunk, DiffLineKind.Added, DiffLineKind.Text, DiffLineKind.Text, DiffLineKind.Header, DiffLineKind.Header, DiffLineKind.Hunk, DiffLineKind.Removed, DiffLineKind.Added],
            lines.Select(l => l.Kind));
        Assert.Equal("f", lines[^1].Path);
    }

    [Fact]
    public void Separators_inside_a_line_do_not_start_a_new_one()
    {
        Assert.Equal(["@@ -1 +1 @@", "-a\rb", "+a\u2028+c"], Scan("@@ -1 +1 @@\r\n-a\rb\r\n+a\u2028+c").Select(l => l.Line));
    }

    [Fact]
    public void Summary_names_files_with_and_without_git_headers_and_sums_repeated_ones()
    {
        var s = DiffSummary.Of("--- /dev/null\n+++ b/new.cs\n@@ -0,0 +1,2 @@\n+a\n+--- b\n--- a/gone.cs\n+++ /dev/null\n@@ -1 +0,0 @@\n-a\n--- a/new.cs\n+++ b/new.cs\n@@ -1 +1 @@\n-a\n+b\n" +
            "diff --git a/pic.png b/pic.png\nBinary files a/pic.png and b/pic.png differ\ndiff --git a/old b/moved\nrename from old\nrename to moved\n");
        Assert.Equal((3, 2), (s.Added, s.Removed));
        Assert.Equal([new DiffStatEntry("new.cs", 3, 1), new DiffStatEntry("gone.cs", 0, 1), new DiffStatEntry("pic.png", 0, 0), new DiffStatEntry("moved", 0, 0)], s.Files);
    }

    [Fact]
    public void Several_files_are_listed_first_and_one_file_is_not()
    {
        const string one = "--- a/a.cs\n+++ b/a.cs\n@@ -1 +1,2 @@\n-x\n+y\n+z\n";
        var c = T.Console(width: 60);
        new DiffRenderer(c, T.Theme(c)).Render(one + "--- a/b.cs\n+++ b/b.cs\n@@ -1 +0,0 @@\n-x\n");
        Assert.Equal(["2 files  +2 -2", "  a.cs  +2 -1", "  b.cs  +0 -1", "--- a/a.cs"], c.Output.Split('\n')[..4]);

        var c2 = T.Console(width: 60);
        new DiffRenderer(c2, T.Theme(c2)).Render(one);
        Assert.StartsWith("--- a/a.cs", c2.Output);
        var c3 = T.Console(width: 60);
        new DiffRenderer(c3, T.Theme(c3)).Render(one + one.Replace("a.cs", "b.cs"), fileList: false);
        Assert.StartsWith("--- a/a.cs", c3.Output);
    }

    [Fact]
    public void The_file_list_of_a_folded_diff_is_bounded()
    {
        var diff = string.Concat(Enumerable.Range(0, 40).Select(i => $"--- a/f{i}\n+++ b/f{i}\n@@ -1 +1 @@\n-x\n+y\n"));
        var c = T.Console();
        Assert.Equal(140, new DiffRenderer(c, T.Theme(c)).Render(diff));
        Assert.Contains("10 more files", c.Output);
        Assert.DoesNotContain("f39", c.Output);
        var full = T.Console();
        new DiffRenderer(full, T.Theme(full)).Render(diff, null);
        Assert.Contains("  f39  +1 -1", full.Output);
    }

    // ---- changed words ----

    private static (string[] Old, string[] New)? Words(string a, string b) => InlineDiff.Compare(a, b) is { } r
        ? (r.Old.Select(x => a[x.Start..x.End]).ToArray(), r.New.Select(x => b[x.Start..x.End]).ToArray()) : null;

    [Fact]
    public void Changed_words_are_found_in_both_lines()
    {
        var r = Words("var total = Sum(items, 0);", "var count = Sum(items, 10);")!.Value;
        Assert.Equal(["total", "0"], r.Old);
        Assert.Equal(["count", "10"], r.New);
        var inserted = Words("Call(a);", "Call(a, b);")!.Value;
        Assert.Empty(inserted.Old);
        Assert.Equal([", b"], inserted.New);
        Assert.Equal(["    "], Words("  return x;", "    return x;")!.Value.New);
        Assert.Equal(["\ud83d\ude00"], Words("say hello \ud83d\ude01", "say hello \ud83d\ude00")!.Value.New);
    }

    [Fact]
    public void Different_equal_and_very_long_lines_are_not_marked()
    {
        Assert.Null(Words("return foo;", "throw new InvalidOperationException(message);"));
        Assert.Null(Words("same", "same"));
        Assert.Null(Words(new string('a', 5000) + " b", new string('a', 5000) + " c"));
    }

    [Fact]
    public void Comparing_lines_of_many_words_is_bounded()
    {
        var a = "start " + string.Concat(Enumerable.Range(0, 950).Select(i => i % 2 == 0 ? "a" : "."));
        var b = "start " + string.Concat(Enumerable.Range(0, 950).Select(i => i % 2 == 0 ? "b" : "."));
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 200; i++) InlineDiff.Compare(a, b);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Changed_words_get_the_stronger_background_on_paired_lines_only(bool light)
    {
        var t = new Theme(true, true, light);
        var output = Ansi("--- a/x.txt\n+++ b/x.txt\n@@ -1,3 +1,2 @@\n-the old value\n-something else entirely\n+the new value\n+zzz\n", t);
        Assert.Contains($"{Bg(t.RemovedWord.Background)}mold", output);
        Assert.Contains($"{Bg(t.AddedWord.Background)}mnew", output);
        Assert.Single(output.Split(Bg(t.AddedWord.Background))[1..]);
        Assert.Single(output.Split(Bg(t.RemovedWord.Background))[1..]);
    }

    // ---- syntax colours ----

    [Fact]
    public void Code_is_coloured_on_the_background_of_its_line()
    {
        var t = new Theme(true, true);
        var output = Ansi("--- a/x.cs\n+++ b/x.cs\n@@ -1,2 +1,2 @@\n return 1;\n-// old\n+var s = \"text\";\n", t);
        Assert.Contains($"{Fg(t.Keyword.Foreground)};{Bg(t.DiffBlock.Background)}mreturn", output);
        Assert.Contains($"{Fg(t.Comment.Foreground)};{Bg(t.RemovedLine.Background)}m// old", output);
        Assert.Contains($"{Fg(t.Keyword.Foreground)};{Bg(t.AddedLine.Background)}mvar", output);
        Assert.Contains($"{Fg(t.StringLiteral.Foreground)};{Bg(t.AddedLine.Background)}m\"text\"", output);
        Assert.DoesNotContain(Fg(t.Keyword.Foreground), Ansi("--- a/x.md\n+++ b/x.md\n@@ -1 +1 @@\n-return\n+var\n", t));
    }

    [Theory]
    [InlineData("a.cs", "return @\"c:\\\" + 'x'; // done", "return|@\"c:\\\"|'x'|// done")]
    [InlineData("a.cs", "var s = $\"\"\"a \"b\" c\"\"\";", "var|$\"\"\"a \"b\" c\"\"\"")]
    [InlineData("a.cs", " * part of a comment", " * part of a comment")]
    [InlineData("a.rs", "fn f<'a>(x: &'a str) {}", "fn")]
    [InlineData("a.py", "def f(): # it's", "def|# it's")]
    [InlineData("a.sh", "if [ $# -gt 0 ]", "if|0")]
    [InlineData("a.sql", "SELECT 'x' -- c", "SELECT|'x'|-- c")]
    [InlineData("a.csproj", "<A B=\"1\" /><!-- c -->", "<A|\"1\"|/>|<!-- c -->")]
    [InlineData("a.json", "{ \"a\": true, \"b\": 12 }", "\"a\"|true|\"b\"|12")]
    public void Tokens_by_language(string path, string code, string expected) =>
        Assert.Equal(expected.Split('|'), CodeHighlighter.For(path)!.Tokens(code, new Theme(true, true)).Select(t => code[t.Start..t.End]));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_text_on_a_changed_line_has_AA_contrast(bool light)
    {
        var t = new Theme(true, true, light);
        Style[] code = [t.Keyword, t.StringLiteral, t.Comment, t.Number];
        foreach (var line in new[] { t.AddedLine, t.RemovedLine, t.DiffBlock })
            Assert.All(code.Append(line), s => Assert.True(ThemeAndDiffTests.Contrast(s.Foreground, line.Background) >= 4.5, $"{s.Foreground} on {line.Background}"));
        foreach (var word in new[] { t.AddedWord, t.RemovedWord })
            Assert.True(ThemeAndDiffTests.Contrast(word.Foreground, word.Background) >= 4.5);
        Assert.True(ThemeAndDiffTests.Contrast(t.Added.Foreground, t.DiffBlock.Background) >= 4.5);
        Assert.True(ThemeAndDiffTests.Contrast(t.Removed.Foreground, t.DiffBlock.Background) >= 4.5);
    }

    [Fact]
    public void Without_colours_nothing_is_marked_and_nothing_is_padded()
    {
        var output = Ansi("--- a/x.cs\n+++ b/x.cs\n@@ -1 +1 @@\n-return a;\n+return b;\n", new Theme(false, true));
        Assert.DoesNotContain("48;", output);
        Assert.DoesNotContain("38;", output);
        Assert.Contains("+return b;", output);
        Assert.DoesNotContain("return b; ", output);
    }

    [Fact]
    public void A_large_diff_is_folded_without_looking_at_its_colours()
    {
        var diff = "--- a/x.cs\n+++ b/x.cs\n@@ -1,300000 +1,300000 @@\n" + string.Concat(Enumerable.Repeat("-return old;\n+return new;\n", 300_000));
        var c = T.Console();
        c.Profile.Capabilities.ColorSystem = ColorSystem.NoColors;
        var clock = Stopwatch.StartNew();
        Assert.Equal(599_943, new DiffRenderer(c, new Theme(true, true)).Render(diff));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), clock.Elapsed.ToString());
    }
}
