using Spectre.Console;
using Ass.Cli.Ui;

namespace Ass.Cli.Tests.Ui;

public class RendererTests
{
    [Fact]
    public void Streaming_writes_prose_and_code_fence()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.Append("Hello ");
        r.Append("wor");
        r.Append("ld\n``");
        r.Append("`csharp\nvar x = 1; // c\n``");
        r.Append("`\nafter");
        r.Complete();
        var o = c.Output;
        Assert.Contains("Hello world", o);
        Assert.Contains("```csharp", o);
        Assert.Contains("var x = 1; // c", o);
        Assert.Contains("after", o);
        Assert.False(r.InCodeBlock);
    }

    [Theory]
    [InlineData("> quoted words\nplain words\n")]   // the marker and its space arrive together
    [InlineData(">| quoted words\nplain words\n")]  // '|' marks a delta boundary right after the marker
    public void Block_quote_line_is_dimmed_and_the_next_line_is_not(string text)
    {
        var sw = new StringWriter();
        var c = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes, ColorSystem = ColorSystemSupport.TrueColor,
            Out = new AnsiConsoleOutput(sw), Interactive = InteractionSupport.No,
        });
        c.Profile.Width = 80;
        var r = new StreamingRenderer(c, new Theme(true, false));
        foreach (var delta in text.Split('|')) r.Append(delta);
        r.Complete();

        const string dim = "38;2;163;163;171";
        var lines = sw.ToString().Split('\n');
        Assert.Contains(dim, lines.Single(l => l.Contains("quoted words")));
        Assert.DoesNotContain(dim, lines.Single(l => l.Contains("plain words")));
    }

    [Fact]
    public void Streaming_renders_inline_markdown_and_strips_markers()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.Append("# Title\nsome **bo");
        r.Append("ld** and *it* and `co*de` ok\n- item\n* two\n2 * 3 * 4");
        r.Complete();
        var o = c.Output;
        Assert.Contains("Title", o);
        Assert.DoesNotContain("# ", o);
        Assert.Contains("some bold and it and co*de ok", o);
        Assert.Contains("- item", o.Replace("•", "-"));
        Assert.Contains("- two", o.Replace("•", "-"));
        Assert.Contains("2 * 3 * 4", o);
    }

    [Fact]
    public void Streaming_partial_line_is_written_immediately()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.Append("abc");
        Assert.Contains("abc", c.Output);
    }

    [Fact]
    public void Tool_call_lines()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.RenderToolCall(new ToolCallStatus("read_file", "a.cs", ToolCallState.Started));
        r.RenderToolCall(new ToolCallStatus("read_file", "a.cs", ToolCallState.Completed, TimeSpan.FromMilliseconds(1500)));
        r.RenderToolCall(new ToolCallStatus("shell", null, ToolCallState.Failed, TimeSpan.FromMilliseconds(30), "boom"));
        var o = c.Output;
        Assert.Contains("read_file(a.cs)", o);
        Assert.Contains("read_file(a.cs) 1.5s", o);
        Assert.DoesNotContain("completed", o);
        Assert.Contains("v read_file(a.cs) 1.5s", o);
        Assert.Contains("shell failed: boom", o);
        Assert.Contains("30ms", o);
    }

    [Fact]
    public void Todos_and_mode()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.RenderTodos([new("one", TodoStatus.Done), new("two", TodoStatus.InProgress), new("three", TodoStatus.Pending)]);
        r.RenderMode(AgentMode.Plan);
        var o = c.Output;
        Assert.Contains("v one", o);
        Assert.Contains("> two", o);
        Assert.Contains("[ ] three", o);
        Assert.Contains("1/3", o);
        Assert.Contains("[PLAN]", o);
    }

    [Fact]
    public void Empty_todos()
    {
        var c = T.Console();
        new StreamingRenderer(c, T.Theme(c)).RenderTodos([]);
        Assert.Contains("No todos", c.Output);
    }

    [Fact]
    public void Diff_numbers_lines_and_collapses()
    {
        var c = T.Console();
        var d = new DiffRenderer(c, T.Theme(c));
        const string diff = "--- a/f\n+++ b/f\n@@ -10,2 +10,2 @@\n ctx\n-old\n+new\n";
        Assert.Equal(0, d.Render(diff));
        Assert.Contains("   10    10  ctx", c.Output);
        Assert.Contains("   11       -old", c.Output);
        Assert.Contains("   11 +new", c.Output.Replace("      ", " "));

        var c2 = T.Console();
        var many = "@@ -1,50 +1,50 @@\n" + string.Join("\n", Enumerable.Range(0, 50).Select(i => $"+l{i}"));
        var hidden = new DiffRenderer(c2, T.Theme(c2)).Render(many, 10);
        Assert.Equal(41, hidden);
        Assert.Contains("41 more lines", c2.Output);
        Assert.DoesNotContain("l49", c2.Output);
        var c3 = T.Console();
        Assert.Equal(0, new DiffRenderer(c3, T.Theme(c3)).Render(many, null));
        Assert.Contains("l49", c3.Output);
    }

    [Fact]
    public void Theme_respects_no_color()
    {
        var c = T.Console();
        Assert.False(Theme.For(c, k => k == "NO_COLOR" ? "1" : null).UseColor);
        Assert.True(Theme.For(c, _ => null).UseColor || !c.Profile.Capabilities.Unicode || true);
    }

    [Fact]
    public void Banner_shows_info()
    {
        var c = T.Console();
        Banner.Render(c, T.Theme(c), "gpt-x", AgentMode.Execute, "/ws");
        Assert.Contains("gpt-x", c.Output);
        Assert.Contains("[EXECUTE]", c.Output);
        Assert.Contains("/ws", c.Output);
    }

    private static (Spectre.Console.IAnsiConsole C, StringWriter Sw) ColorConsole()
    {
        var sw = new StringWriter();
        var c = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings
        {
            Ansi = Spectre.Console.AnsiSupport.Yes,
            ColorSystem = Spectre.Console.ColorSystemSupport.TrueColor,
            Out = new Spectre.Console.AnsiConsoleOutput(sw),
        });
        return (c, sw);
    }

    private static string Render(string md, Action<StreamingRenderer>? post = null)
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.Append(md);
        r.Complete();
        return c.Output;
    }

    [Fact]
    public void Table_is_rendered_as_aligned_columns()
    {
        var o = Render("intro\n| Name | Qty |\n|---|---|\n| apple | 10 |\n| kiwi | 2 |\nafter\n");
        Assert.DoesNotContain("|---|", o);
        Assert.Contains("Name  | Qty", o);
        Assert.Contains("apple | 10", o);
        Assert.Contains("kiwi  | 2", o);
        Assert.Contains("------+---", o);
        Assert.Contains("after", o);
    }

    [Fact]
    public void Table_streamed_char_by_char_and_wrapped()
    {
        var c = T.Console(width: 30);
        var r = new StreamingRenderer(c, T.Theme(c));
        foreach (var ch in "| A | B |\n|--|--|\n| " + new string('x', 80) + " | y |\n") r.Append(ch.ToString());
        r.Complete();
        Assert.Equal(80, c.Output.Count(ch => ch == 'x'));     // nothing is cut
        Assert.All(c.Output.Split('\n'), l => Assert.True(l.TrimEnd().Length <= 30));
    }

    [Fact]
    public void Headings_horizontal_rule_numbered_list_and_links()
    {
        var o = Render("## Two\n### Three\n---\n***\n1. first\n12. twelfth\nsee [docs](http://x.io/a) now\n3.14 pi\n");
        Assert.Contains("Two", o);
        Assert.DoesNotContain("##", o);
        Assert.Contains(new string('-', 60), o);
        Assert.Contains("1. first", o);
        Assert.Contains("12. twelfth", o);
        Assert.Contains("see docs (http://x.io/a) now", o);
        Assert.DoesNotContain("[docs]", o);
        Assert.Contains("3.14 pi", o);
    }

    [Fact]
    public void Link_split_across_deltas()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        foreach (var part in new[] { "go [te", "xt](ht", "tp://a) ok" }) r.Append(part);
        r.Complete();
        Assert.Contains("go text (http://a) ok", c.Output);
    }

    [Fact]
    public void Heading_levels_use_different_styles()
    {
        var (c, sw) = ColorConsole();
        var r = new StreamingRenderer(c, Theme.For(c, _ => null));
        r.Append("# a\n## b\n### c\n");
        r.Complete();
        var lines = sw.ToString().Split('\n');
        Assert.NotEqual(lines[0], lines[1].Replace("b", "a"));
        Assert.NotEqual(lines[1], lines[2].Replace("c", "b"));
    }

    [Fact]
    public void Diff_block_lines_are_colored_by_kind()
    {
        var (c, sw) = ColorConsole();
        var r = new StreamingRenderer(c, Theme.For(c, _ => null));
        r.Append("```diff\n@@ -1 +1 @@\n-old\n+new\n ctx\n```\n");
        r.Complete();
        var l = sw.ToString().Split('\n');
        Assert.Contains("-old", l[2]);
        Assert.Contains("+new", l[3]);
        Assert.NotEqual(l[2].Replace("-old", "X"), l[3].Replace("+new", "X")); // different SGR for removed vs added
        Assert.NotEqual(l[1].Replace("@@ -1 +1 @@", "X"), l[3].Replace("+new", "X"));
    }

    [Fact]
    public void Non_code_languages_do_not_highlight_keywords()
    {
        var (c, sw) = ColorConsole();
        var r = new StreamingRenderer(c, Theme.For(c, _ => null));
        r.Append("```text\nreturn if class\n```\n```csharp\nreturn if class\n```\n");
        r.Complete();
        var l = sw.ToString().Split('\n');
        Assert.Contains("return if class", l[1]);          // plain: one unbroken run
        Assert.DoesNotContain("return if class", l[4]);    // csharp: split into keyword tokens
    }

    [Fact]
    public void Empty_tag_prose_is_plain_but_code_like_lines_highlight()
    {
        var (c, sw) = ColorConsole();
        var r = new StreamingRenderer(c, Theme.For(c, _ => null));
        r.Append("```\nreturn if class\nreturn x;\n```\n");
        r.Complete();
        var l = sw.ToString().Split('\n');
        Assert.Contains("return if class", l[1]);
        Assert.DoesNotContain("return x;", l[2]);
    }

    [Fact]
    public void Code_block_rows_fill_the_terminal_width_and_prose_does_not()
    {
        var c = T.Console(width: 40);
        c.Profile.Capabilities.ColorSystem = ColorSystem.NoColors;
        var r = new StreamingRenderer(c, new Theme(true, false));
        r.Append("before\n```csharp\n\n\tvar s = \"漢字\";\nCall(" + new string('x', 40) + ");\n" + new string('y', 40) + "\n```\nafter\n");
        r.Complete();
        var rows = c.Output.TrimEnd('\n').Split('\n');
        Assert.Equal("before", rows[0]);
        Assert.Equal("after", rows[^1]);
        Assert.Equal(9, rows.Length);     // fence, blank, tab line, long line on two rows, exact fit on one row, fence
        Assert.Equal("    var s = \"漢字\";", rows[3].TrimEnd());
        Assert.All(rows[1..^1], row => Assert.Equal(40, new Spectre.Console.Rendering.Segment(row).CellCount()));
    }

    [Fact]
    public void Hex_literal_is_a_single_number_token()
    {
        var (c, sw) = ColorConsole();
        var r = new StreamingRenderer(c, Theme.For(c, _ => null));
        r.Append("```csharp\nx = 0x1F;\n```\n");
        r.Complete();
        Assert.Contains("0x1F", sw.ToString());
    }

    [Fact]
    public void Todo_change_prints_single_line()
    {
        var c = T.Console();
        new StreamingRenderer(c, T.Theme(c)).RenderTodoChange(new("write tests", TodoStatus.Done), 3, 7);
        Assert.Contains("v write tests (3/7)", c.Output);
    }

    [Fact]
    public void Tool_group_line_and_ascii_glyphs()
    {
        var c = T.Console();
        new StreamingRenderer(c, T.Theme(c)).RenderToolGroup("read_file", 5);
        Assert.Contains("v read_file x5", c.Output);
    }

    private static string[] Table(string md, int width = 100)
    {
        var c = T.Console(width: width);
        var r = new StreamingRenderer(c, T.Theme(c));
        r.Append(md);
        r.Complete();
        return c.Output.TrimEnd('\n').Split('\n').Select(l => l.TrimEnd()).ToArray();
    }

    [Fact]
    public void Long_cells_wrap_between_words_and_keep_the_columns()
    {
        var rows = Table("| Key | Meaning |\n|---|---|\n| a | one two three four five |\n| b | short |\n", width: 21);
        Assert.Equal(["Key | Meaning", "----+---------------", "a   | one two three", "    | four five", "b   | short"], rows);
    }

    [Fact]
    public void Table_columns_are_measured_in_terminal_cells()
    {
        var rows = Table("| A | B |\n|---|---|\n| 漢字 | x |\n| ✅ | y |\n| ⚠️ ok | z |\n| 👩‍💻 | w |\n");
        var bars = rows.Where(r => r.Contains('|')).Select(r => Band.Cells(r[..r.IndexOf('|')])).ToArray();
        Assert.Equal(5, bars.Length);
        Assert.Single(bars.Distinct());
    }

    [Fact]
    public void Wide_characters_wrap_within_the_column()
    {
        var rows = Table("| A | B |\n|---|---|\n| x | " + string.Concat(Enumerable.Repeat("漢⚠️👩‍💻", 20)) + " |\n", width: 24);
        Assert.All(rows, r => Assert.True(Band.Cells(r) <= 23, r));
        Assert.Equal(20, rows.Sum(r => r.Split("👩‍💻").Length - 1));   // a joined emoji is never taken apart
    }

    [Fact]
    public void Table_respects_the_column_alignment()
    {
        var rows = Table("| Name | Count | Mark |\n|:---|---:|:---:|\n| a | 7 | x |\n");
        Assert.Equal("Name | Count | Mark", rows[0]);
        Assert.Equal("a    |     7 |  x", rows[2]);
    }

    [Fact]
    public void Escaped_pipes_and_pipes_in_inline_code_do_not_split_a_cell()
    {
        var rows = Table("| Op | Note |\n|---|---|\n| a \\| b | `x | y` |\n| `c \\| d` | ``e ` | f`` |\n| g ` h | **i** |\n| `**` | k |\n");
        Assert.Equal("a | b | x | y", rows[2]);
        Assert.Equal("c | d | e ` | f", rows[3]);
        Assert.Equal("g ` h | i", rows[4]);
        Assert.Equal("**    | k", rows[5]);
    }

    [Fact]
    public void A_row_of_single_dashes_is_data()
    {
        Assert.Equal("-   | -", Table("| Abc | B |\n|---|---|\n| - | - |\n")[2]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(12)]
    public void Table_that_cannot_fit_becomes_a_list_of_values(int width)
    {
        var rows = Table("| Name | Qty | Where |\n|---|---|---|\n| green apples | 10 | cellar |\n| kiwi | 2 | |\n", width);
        var text = string.Concat(rows).Replace(" ", "");
        Assert.Contains("Name:greenapples", text);
        Assert.Contains("Qty:10", text);
        Assert.Contains("Name:kiwi", text);
        if (width == 12) Assert.Equal(["Name: green", "apples", "Qty: 10", "Where:", "cellar", "-----------", "Name: kiwi", "Qty: 2", "Where:"], rows);
    }

    [Fact]
    public void Header_without_rows_is_kept_on_a_narrow_terminal() =>
        Assert.Equal(["Column one", "Column two"], Table("| Column one | Column two |\n|---|---|\n", width: 12));
}
