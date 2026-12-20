using Ass.Cli.Ui;

namespace Ass.Cli.Tests.Ui;

public class LineEditorTests
{
    private sealed class Keys(IEnumerable<ConsoleKeyInfo> k) : IKeySource
    {
        private readonly Queue<ConsoleKeyInfo> _q = new(k);
        public ConsoleKeyInfo ReadKey() => _q.Dequeue();
    }

    private static ConsoleKeyInfo K(ConsoleKey k, char c = '\0', ConsoleModifiers m = 0) =>
        new(c, k, m.HasFlag(ConsoleModifiers.Shift), m.HasFlag(ConsoleModifiers.Alt), m.HasFlag(ConsoleModifiers.Control));

    private static IEnumerable<ConsoleKeyInfo> Type(string s) =>
        s.Select(ch => ch == '\\' ? K(ConsoleKey.Oem5, ch) : K(ConsoleKey.A, ch));

    private static LineEditor Editor(IEnumerable<ConsoleKeyInfo> keys, InputHistory? h = null) => new(new Keys(keys), new StringWriter(), h);

    [Fact]
    public void Types_and_submits()
    {
        var e = Editor([.. Type("hi"), K(ConsoleKey.Enter, '\r')]);
        Assert.Equal("hi", e.ReadLine("> "));
        Assert.Equal(["hi"], e.History.Items);
    }

    [Fact]
    public void Backspace_and_cursor_insert()
    {
        var e = Editor([.. Type("abd"), K(ConsoleKey.LeftArrow), K(ConsoleKey.A, 'c'), K(ConsoleKey.Home), K(ConsoleKey.Delete), K(ConsoleKey.End), K(ConsoleKey.Backspace), K(ConsoleKey.Enter, '\r')]);
        Assert.Equal("bc", e.ReadLine("> "));
    }

    [Fact]
    public void History_up_down()
    {
        var h = new InputHistory();
        h.Add("first"); h.Add("second");
        var e = Editor([.. Type("x"), K(ConsoleKey.UpArrow), K(ConsoleKey.UpArrow), K(ConsoleKey.DownArrow), K(ConsoleKey.DownArrow), K(ConsoleKey.Enter, '\r')], h);
        Assert.Equal("x", e.ReadLine("> "));
        var e2 = Editor([K(ConsoleKey.UpArrow), K(ConsoleKey.UpArrow), K(ConsoleKey.Enter, '\r')], h);
        Assert.Equal("second", e2.ReadLine("> ")); // history now has "x" last; up,up => second
    }

    [Fact]
    public void Trailing_backslash_continues()
    {
        var e = Editor([.. Type("line1\\"), K(ConsoleKey.Enter, '\r'), .. Type("line2"), K(ConsoleKey.Enter, '\r')]);
        Assert.Equal("line1\nline2", e.ReadLine("> "));
    }

    [Fact]
    public void Shift_tab_toggles_mode_and_keeps_text()
    {
        var calls = 0;
        var e = Editor([.. Type("ab"), K(ConsoleKey.Tab, '\t', ConsoleModifiers.Shift), .. Type("c"), K(ConsoleKey.Enter, '\r')]);
        e.OnToggleMode = () => calls++;
        Assert.Equal("abc", e.ReadLine("> "));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Raw_back_tab_escape_sequence_toggles_mode()
    {
        var calls = 0;
        var e = Editor([.. Type("x"), K(ConsoleKey.Escape, '\u001b'), K(ConsoleKey.Oem4, '['), K(ConsoleKey.Z, 'Z'), K(ConsoleKey.Enter, '\r')]);
        e.OnToggleMode = () => calls++;
        Assert.Equal("x", e.ReadLine("> "));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Plain_tab_and_unknown_escape_sequences_do_not_toggle()
    {
        var calls = 0;
        var e = Editor([K(ConsoleKey.Tab, '\t'), K(ConsoleKey.Escape, '\u001b'), K(ConsoleKey.Oem4, '['), K(ConsoleKey.A, 'A'), .. Type("ok"), K(ConsoleKey.Enter, '\r')]);
        e.OnToggleMode = () => calls++;
        Assert.Equal("ok", e.ReadLine("> "));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void Shift_enter_continues()
    {
        var e = Editor([.. Type("a"), K(ConsoleKey.Enter, '\r', ConsoleModifiers.Shift), .. Type("b"), K(ConsoleKey.Enter, '\r')]);
        Assert.Equal("a\nb", e.ReadLine("> "));
    }

    [Fact]
    public void Ctrl_d_on_empty_returns_null()
    {
        var e = Editor([K(ConsoleKey.D, '\u0004', ConsoleModifiers.Control)]);
        Assert.Null(e.ReadLine("> "));
    }

    [Fact]
    public void History_persists_and_dedups()
    {
        var h = new InputHistory();
        h.Add("a"); h.Add("a"); h.Add(" "); h.Add("b\nc");
        var p = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".hist");
        try
        {
            h.Save(p);
            var h2 = new InputHistory();
            h2.Load(p);
            Assert.Equal(["a", "b\nc"], h2.Items);
        }
        finally { File.Delete(p); }
    }

    [Fact]
    public void Tab_completes_unique_slash_command()
    {
        var e = Editor([.. Type("/he"), K(ConsoleKey.Tab, '\t'), K(ConsoleKey.Enter, '\r')]);
        e.Completer = Ass.Cli.Ui.Commands.SlashCommandRegistry.CreateDefault().Complete;
        Assert.Equal("/help ", e.ReadLine("> "));
    }

    private static readonly Func<string, IReadOnlyList<CompletionItem>> AaAb =
        t => t.StartsWith('/') && "/aa ".StartsWith(t) ? [new("/aa ", "first"), new("/ab ", "second")] : [];

    [Fact]
    public void Tab_extends_common_prefix_then_selects_then_accepts()
    {
        var e = Editor([.. Type("/"), K(ConsoleKey.Tab, '\t'), K(ConsoleKey.Tab, '\t'), K(ConsoleKey.DownArrow), K(ConsoleKey.Tab, '\t'), K(ConsoleKey.Enter, '\r')]);
        e.Completer = t => t.StartsWith("/a") || t == "/" ? [new("/aa ", "x"), new("/ab ", "y")] : [];
        Assert.Equal("/ab ", e.ReadLine("> "));
    }

    [Fact]
    public void Menu_lists_candidates_below_line_and_arrows_pick_one()
    {
        var o = new StringWriter();
        var e = new LineEditor(new Keys([.. Type("/"), K(ConsoleKey.DownArrow), K(ConsoleKey.DownArrow), K(ConsoleKey.Enter, '\r'), K(ConsoleKey.Enter, '\r')]), o);
        e.Completer = t => t == "/" ? [new("/aa ", "first"), new("/ab ", "second")] : [];
        Assert.Equal("/ab ", e.ReadLine("> "));
        Assert.Contains("first", o.ToString());
        Assert.Contains("second", o.ToString());
    }

    [Fact]
    public void Enter_without_selection_submits_typed_text()
    {
        var e = Editor([.. Type("/a"), K(ConsoleKey.Enter, '\r')]);
        e.Completer = AaAb;
        Assert.Equal("/a", e.ReadLine("> "));
    }
}
