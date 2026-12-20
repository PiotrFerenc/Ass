using System.Text;
using Ass.Cli.Ui;
using Spectre.Console;

namespace Ass.Cli.Tests.Ui;

/// <summary>
/// The renderer writes once per delta, so where the stream is cut must not change what ends up on screen: every sample is fed whole,
/// cut in two at every position and one character at a time, and the text and the style of every character are compared.
/// </summary>
public class StreamingSplitTests
{
    public static TheoryData<string> Samples() => new()
    {
        "plain text with a tab\there and unicode zażółć 日本語 ok\n",
        "some **bold** and *it* and `co*de` and 2 * 3 * 4 and a*b and **x*y*z** end*\n",
        "trailing star *\nnext * line **\n*\n**\n***\n",
        "# Title\n## Two\n### Three\n####### seven\n#no space\n#\n",
        "- item\n* two\n  - nested **b**\n-not a bullet\n--\n---\n- \n",
        "1. first\n12. twelfth\n3.14 pi\n1) paren\n1234. too long\n7\n7.\n",
        "see [docs](http://x.io/a) now, [empty]() and [text] (not a link) and [a](b)[c](d)\n",
        "broken [link](http://x.io/a b) and [unclosed bracket to the end of the line\n",
        "[" + new string('x', 80) + "](u) fits, [" + new string('y', 81) + "](u) does not\n",
        "an unclosed [ followed by " + new string('z', 120) + " [k](v) tail\n",
        "in code `[not](alink)` and `**not bold**` then [real](link)\n",
        "> quote **b**\n  > indented quote\n",
        "intro\n| Name | Qty |\n|---|---|\n| apple | 10 |\n| kiwi | 2 |\nafter\n",
        "| A | B |\n|--|--|\n| 1 | 2 |\n  indented after table\n| C |\n",
        "text\n```csharp\nvar x = 1; // c\nreturn \"s\" + 0x1F;\n```\nafter\n``\n`\n",
        "```\nreturn if class\nreturn x;\n```\n```diff\n@@ -1 +1 @@\n-old\n+new\n ctx\n```\n```json\n{\"a\": 1, \"b\": true}\n```\n",
        "```python\ndef f(x):  # comment\n    return x\n```\n```yaml\na: 1 # c\n```\n```text\nplain [x](y) **z**\n```",
        "no trailing newline with *star",
        "crlf line\r\nsecond **b**\r\n",
        "\n\n  \nblank lines above\n",
    };

    private sealed record Cell(char Ch, string Sgr);

    private static (string Plain, List<Cell> Styled) Render(Action<Action<string>> feed)
    {
        var plain = T.Console();
        var rp = new StreamingRenderer(plain, T.Theme(plain));
        feed(rp.Append);
        rp.Complete();

        var sw = new StringWriter();
        var color = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            ColorSystem = ColorSystemSupport.TrueColor,
            Out = new AnsiConsoleOutput(sw),
        });
        color.Profile.Width = 100;
        var rc = new StreamingRenderer(color, Theme.For(color, _ => null));
        feed(rc.Append);
        rc.Complete();
        return (plain.Output, Cells(sw.ToString()));
    }

    /// <summary>Every visible character with the SGR state it was written in.</summary>
    private static List<Cell> Cells(string ansi)
    {
        var cells = new List<Cell>();
        var sgr = "";
        for (var i = 0; i < ansi.Length; i++)
        {
            if (ansi[i] == '\u001b' && i + 1 < ansi.Length && ansi[i + 1] == '[')
            {
                var end = i + 2;
                while (end < ansi.Length && !char.IsLetter(ansi[end])) end++;
                var seq = ansi[(i + 2)..end];
                if (end < ansi.Length && ansi[end] == 'm') sgr = seq is "0" or "" ? "" : sgr + ";" + seq;
                i = end;
                continue;
            }
            cells.Add(new Cell(ansi[i], ansi[i] is '\n' or '\r' ? "" : sgr));
        }
        return cells;
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Output_does_not_depend_on_where_the_stream_is_cut(string text)
    {
        var whole = Render(a => a(text));
        for (var k = 1; k < text.Length; k++)
        {
            var cut = Render(a => { a(text[..k]); a(text[k..]); });
            Assert.True(whole.Plain == cut.Plain, $"cut at {k}:\n{cut.Plain}\n--- whole:\n{whole.Plain}");
            Assert.True(whole.Styled.SequenceEqual(cut.Styled), $"styles differ when cut at {k}");
        }
        var chars = Render(a => { foreach (var ch in text) a(ch.ToString()); });
        Assert.Equal(whole.Plain, chars.Plain);
        Assert.True(whole.Styled.SequenceEqual(chars.Styled), "styles differ when fed one character at a time");
        var threes = Render(a => { foreach (var part in text.Chunk(3)) a(new string(part)); });
        Assert.Equal(whole.Plain, threes.Plain);
        Assert.True(whole.Styled.SequenceEqual(threes.Styled), "styles differ when fed three characters at a time");
    }

    /// <summary>Counts console writes; everything else goes to the wrapped console.</summary>
    private sealed class CountingConsole(IAnsiConsole inner) : IAnsiConsole
    {
        public int Writes { get; private set; }
        public Profile Profile => inner.Profile;
        public IAnsiConsoleCursor Cursor => inner.Cursor;
        public IAnsiConsoleInput Input => inner.Input;
        public IExclusivityMode ExclusivityMode => inner.ExclusivityMode;
        public Spectre.Console.Rendering.RenderPipeline Pipeline => inner.Pipeline;
        public void Clear(bool home) => inner.Clear(home);
        public void WriteAnsi(Action<AnsiWriter> action) => inner.WriteAnsi(action);
        public void Write(Spectre.Console.Rendering.IRenderable renderable) { Writes++; inner.Write(renderable); }
    }

    [Fact]
    public void A_delta_is_one_console_write_and_a_code_line_is_one_write()
    {
        var inner = T.Console();
        var c = new CountingConsole(inner);
        var r = new StreamingRenderer(c, T.Theme(inner));
        r.Append("Hello **bold** and `code` and [a link](http://x) in one delta");
        Assert.Equal(1, c.Writes);
        r.Append(" more");
        Assert.Equal(2, c.Writes);
        r.Append("\n");
        Assert.Equal(3, c.Writes);
        r.Append("```csharp\n");
        var before = c.Writes;
        r.Append("public static int F(string s) { return s.Length + 0x1F; } // comment\n");
        Assert.Equal(before + 1, c.Writes);
        Assert.Contains("Hello bold and code and a link (http://x) in one delta more\n", inner.Output);
        Assert.Contains("public static int F(string s) { return s.Length + 0x1F; } // comment\n", inner.Output);
    }

    [Fact]
    public void Undecided_tails_are_held_back_until_more_text_arrives()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        r.Append("a *");
        Assert.Equal("a ", c.Output);          // "*" may still become "**"
        r.Append("*b** [te");
        Assert.Equal("a b ", c.Output);        // the link is still arriving
        r.Append("xt](http://u");
        Assert.Equal("a b ", c.Output);
        r.Append(") ok\n``");
        Assert.Equal("a b text (http://u) ok\n", c.Output);   // "``" may still become a code fence
        r.Append("`\n");
        Assert.True(r.InCodeBlock);
    }

    [Fact]
    public void Unclosed_bracket_holds_back_at_most_the_link_text_limit()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        var held = "[" + new string('x', StreamingRenderer.MaxLinkText);
        r.Append("see " + held);
        Assert.Equal("see ", c.Output);
        r.Append("x");                         // one more character: this can no longer be a link
        Assert.Equal("see " + held + "x", c.Output);
        r.Append(" and the rest of the line is written as it arrives");
        Assert.EndsWith("as it arrives", c.Output);
    }

    [Fact]
    public void Indented_text_after_a_table_is_written_below_the_table()
    {
        var c = T.Console();
        var r = new StreamingRenderer(c, T.Theme(c));
        foreach (var ch in "| A | B |\n|--|--|\n| 1 | 2 |\n  after\n") r.Append(ch.ToString());
        r.Complete();
        Assert.Equal("A | B\n--+--\n1 | 2\n  after\n", c.Output);
    }
}
