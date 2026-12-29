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

    // ---- bracketed paste ----

    /// <summary>The keys .NET delivers for a marked paste on Unix: every character on its own, CR as Enter and LF as Ctrl+Enter.</summary>
    private static IEnumerable<ConsoleKeyInfo> Paste(string s) => Raw("\u001b[200~" + s + "\u001b[201~");

    private static IEnumerable<ConsoleKeyInfo> Raw(string s) => s.Select(c => c switch
    {
        '\r' => K(ConsoleKey.Enter, c),
        '\n' => K(ConsoleKey.Enter, c, ConsoleModifiers.Control),
        '\t' => K(ConsoleKey.Tab, c),
        '\u001b' => K(ConsoleKey.Escape, c),
        _ => K(ConsoleKey.None, c),
    });

    private static readonly ConsoleKeyInfo Enter = K(ConsoleKey.Enter, '\r');
    private static ConsoleKeyInfo Ctrl(ConsoleKey k) => K(k, k is >= ConsoleKey.A and <= ConsoleKey.Z ? (char)(k - ConsoleKey.A + 1) : '\0', ConsoleModifiers.Control);
    private static ConsoleKeyInfo Alt(ConsoleKey k, char c = '\0') => K(k, c, ConsoleModifiers.Alt);

    [Theory]
    [InlineData("one\rtwo\rthree", "one\ntwo\nthree")]
    [InlineData("one\r\ntwo\nthree\r\r", "one\ntwo\nthree\n\n")]
    [InlineData("\tx\u001b[31mred\u001b[0m\u0007~", "\txred~")]
    public void Pasted_line_breaks_belong_to_the_entry(string pasted, string expected)
    {
        var e = Editor([.. Type("a "), .. Paste(pasted), .. Type("!"), Enter]);
        Assert.Equal("a " + expected + "!", e.ReadLine("> "));
    }

    [Fact]
    public void Long_paste_is_a_placeholder_on_screen_and_complete_in_the_text()
    {
        var text = string.Join('\n', Enumerable.Range(1, 120).Select(i => $"line {i}"));
        var o = new StringWriter();
        var e = new LineEditor(new Keys([.. Type("see "), .. Paste(text), .. Type(" ok"), Enter]), o);
        Assert.Equal($"see {text} ok", e.ReadLine("> "));
        Assert.Contains("see [pasted 120 lines]", o.ToString());
        Assert.DoesNotContain("line 7", o.ToString());
        Assert.Equal($"see {text} ok", e.History.Items[^1]);

        var wide = new string('x', LineEditor.MaxPastedLength + 1);
        o = new StringWriter();
        Assert.Equal(wide, new LineEditor(new Keys([.. Paste(wide), Enter]), o).ReadLine("> "));
        Assert.Contains("[pasted 1001 characters]", o.ToString());
    }

    [Fact]
    public void Placeholder_is_passed_and_deleted_as_one_character()
    {
        var text = string.Concat(Enumerable.Repeat("x\n", 20));
        Assert.Equal("ab", Editor([.. Type("ab"), .. Paste(text), K(ConsoleKey.Backspace), Enter]).ReadLine("> "));
        Assert.Equal("a!" + text + "b", Editor([.. Type("a"), .. Paste(text), .. Type("b"), K(ConsoleKey.LeftArrow), K(ConsoleKey.LeftArrow), .. Type("!"), Enter]).ReadLine("> "));
    }

    [Fact]
    public void Paste_marking_is_on_only_while_reading()
    {
        var o = new StringWriter();
        var e = new LineEditor(new Keys([.. Type("a"), Enter]), o) { BracketedPaste = true };
        e.ReadLine("> ");
        Assert.StartsWith("\u001b[?2004h", o.ToString());
        Assert.EndsWith("\u001b[?2004l", o.ToString());

        o = new StringWriter();
        e = new LineEditor(new HandoffKeySource(() => { Thread.Sleep(Timeout.Infinite); return default; }), o) { BracketedPaste = true };
        using var cts = new CancellationTokenSource(50);
        Assert.ThrowsAny<OperationCanceledException>(() => e.ReadLine("> ", cts.Token));
        Assert.EndsWith("\u001b[?2004l", o.ToString());
    }

    // ---- several lines ----

    [Fact]
    public void Recalled_entry_keeps_its_line_breaks_and_can_be_edited_line_by_line()
    {
        var h = new InputHistory();
        h.Add("older"); h.Add("one\ntwo\nthree");
        Assert.Equal("one\ntwo\nthree", Editor([K(ConsoleKey.UpArrow), Enter], h).ReadLine("> "));
        Assert.Equal("one!\n?two\nthree", Editor([K(ConsoleKey.UpArrow), K(ConsoleKey.UpArrow), K(ConsoleKey.Home), .. Type("?"),
            K(ConsoleKey.UpArrow), K(ConsoleKey.End), .. Type("!"), Enter], h).ReadLine("> "));
    }

    [Fact]
    public void Up_on_the_first_line_goes_to_older_entries()
    {
        var h = new InputHistory();
        h.Add("older"); h.Add("one\ntwo");
        var up = K(ConsoleKey.UpArrow);
        Assert.Equal("older", Editor([up, up, up, Enter], h).ReadLine("> "));
    }

    [Theory]
    [InlineData("\u001b[13;2u")]
    [InlineData(null)]
    public void Alt_enter_and_the_extended_shift_enter_sequence_break_the_line(string? sequence)
    {
        var e = Editor([.. Type("a"), .. sequence is null ? [Alt(ConsoleKey.Enter, '\r')] : Raw(sequence), .. Type("b"), Enter]);
        Assert.Equal("a\nb", e.ReadLine("> "));
    }

    [Fact]
    public void Typed_line_break_can_be_deleted()
    {
        Assert.Equal("ab", Editor([.. Type("a\\"), Enter, .. Type("b"), K(ConsoleKey.Home), K(ConsoleKey.Backspace), Enter]).ReadLine("> "));
    }

    // ---- shortcuts ----

    [Fact]
    public void Ctrl_a_and_e_go_to_the_ends_of_the_line() =>
        Assert.Equal("<ab>", Editor([.. Type("ab"), Ctrl(ConsoleKey.A), .. Type("<"), Ctrl(ConsoleKey.E), .. Type(">"), Enter]).ReadLine("> "));

    [Fact]
    public void Ctrl_w_deletes_the_word_before_the_cursor() =>
        Assert.Equal("one ", Editor([.. Type("one two/three.x  "), Ctrl(ConsoleKey.W), Enter]).ReadLine("> "));

    [Fact]
    public void Ctrl_k_deletes_to_the_end_of_the_line_then_the_line_break()
    {
        ConsoleKeyInfo[] start = [.. Paste("ab\ncd"), K(ConsoleKey.UpArrow), K(ConsoleKey.LeftArrow)];
        Assert.Equal("a\ncd", Editor([.. start, Ctrl(ConsoleKey.K), Enter]).ReadLine("> "));
        Assert.Equal("acd", Editor([.. start, Ctrl(ConsoleKey.K), Ctrl(ConsoleKey.K), Enter]).ReadLine("> "));
    }

    [Fact]
    public void Ctrl_u_clears_the_line_and_repeated_the_one_above()
    {
        Assert.Equal("ab\nx", Editor([.. Paste("ab\ncd"), Ctrl(ConsoleKey.U), .. Type("x"), Enter]).ReadLine("> "));
        Assert.Equal("x", Editor([.. Paste("ab\ncd"), Ctrl(ConsoleKey.U), Ctrl(ConsoleKey.U), Ctrl(ConsoleKey.U), .. Type("x"), Enter]).ReadLine("> "));
    }

    [Fact]
    public void Ctrl_arrows_and_alt_letters_move_by_word()
    {
        Assert.Equal("one *two+ three", Editor([.. Type("one two three"), Ctrl(ConsoleKey.LeftArrow), Ctrl(ConsoleKey.LeftArrow), .. Type("*"),
            Ctrl(ConsoleKey.RightArrow), .. Type("+"), Enter]).ReadLine("> "));
        Assert.Equal("one *two+ three", Editor([.. Type("one two three"), Alt(ConsoleKey.B, 'b'), Alt(ConsoleKey.B, 'b'), .. Type("*"),
            Alt(ConsoleKey.F, 'f'), .. Type("+"), Enter]).ReadLine("> "));
        Assert.Equal("one.", Editor([.. Type("one.two"), Alt(ConsoleKey.Backspace, '\u007f'), Enter]).ReadLine("> "));
    }

    /// <summary>Unix delivers Alt+letter as Esc and the letter, both at once.</summary>
    private sealed class WaitingKeys(IEnumerable<ConsoleKeyInfo> k) : IKeySource
    {
        private readonly Queue<ConsoleKeyInfo> _q = new(k);
        public ConsoleKeyInfo ReadKey() => _q.Dequeue();
        public bool KeyAvailable => _q.Count > 0;
    }

    [Fact]
    public void Alt_letter_as_an_escape_sequence_moves_by_word_and_a_lone_escape_does_not()
    {
        ConsoleKeyInfo[] keys = [.. Type("one two"), .. Raw("\u001bb"), .. Type("x"), Enter];
        Assert.Equal("one xtwo", new LineEditor(new WaitingKeys(keys), new StringWriter()).ReadLine("> "));
        ConsoleKeyInfo[] altEnter = [.. Type("a"), .. Raw("\u001b\r"), .. Type("b"), Enter];
        Assert.Equal("a\nb", new LineEditor(new WaitingKeys(altEnter), new StringWriter()).ReadLine("> "));
        Assert.Equal("one twobx", new LineEditor(new Keys(keys), new StringWriter()).ReadLine("> "));
    }

    [Fact]
    public void Alt_gr_characters_are_text()
    {
        var altGr = K(ConsoleKey.A, '\u0105', ConsoleModifiers.Control | ConsoleModifiers.Alt);
        Assert.Equal("x\u0105", Editor([.. Type("x"), altGr, Enter]).ReadLine("> "));
    }

    // ---- history search ----

    private static InputHistory Searchable()
    {
        var h = new InputHistory();
        foreach (var e in new[] { "fix tests A", "build", "Fix tests B", "commit" }) h.Add(e);
        return h;
    }

    [Fact]
    public void Ctrl_r_finds_the_newest_match_and_again_an_older_one()
    {
        var r = Ctrl(ConsoleKey.R);
        // Enter takes the entry into the line, the second Enter submits it
        Assert.Equal("Fix tests B!", Editor([r, .. Type("fix"), Enter, K(ConsoleKey.End), .. Type("!"), Enter], Searchable()).ReadLine("> "));
        Assert.Equal("fix tests A", Editor([r, .. Type("fix"), r, r, r, Enter, Enter], Searchable()).ReadLine("> "));   // stays on the oldest
        Assert.Equal("build", Editor([r, .. Type("bux"), K(ConsoleKey.Backspace), Enter, Enter], Searchable()).ReadLine("> "));
    }

    [Fact]
    public void Escape_and_a_search_without_a_match_return_the_typed_line()
    {
        var r = Ctrl(ConsoleKey.R);
        Assert.Equal("draft", Editor([.. Type("draf"), r, .. Type("fix"), K(ConsoleKey.Escape, '\u001b'), .. Type("t"), Enter], Searchable()).ReadLine("> "));
        Assert.Equal("draft", Editor([.. Type("draft"), r, .. Type("nope"), Enter, Enter], Searchable()).ReadLine("> "));
    }

    [Fact]
    public void Another_key_ends_the_search_and_acts_on_the_entry_found()
    {
        Assert.Equal(">build", Editor([Ctrl(ConsoleKey.R), .. Type("ild"), Ctrl(ConsoleKey.A), .. Type(">"), Enter], Searchable()).ReadLine("> "));
        // Down leads back through the newer entries to what was typed before
        var down = K(ConsoleKey.DownArrow);
        Assert.Equal("draft", Editor([.. Type("draft"), Ctrl(ConsoleKey.R), .. Type("ild"), Enter, down, down, down, Enter], Searchable()).ReadLine("> "));
    }

    // ---- @path ----

    private static LineEditor PathEditor(IEnumerable<ConsoleKeyInfo> keys, List<string>? asked = null)
    {
        var e = Editor(keys);
        e.PathCompleter = t =>
        {
            asked?.Add(t);
            return new[] { "src/", "src/App.cs", "README.md" }.Where(p => p.Contains(t, StringComparison.OrdinalIgnoreCase)).Select(p => new CompletionItem($"@{p} ")).ToList();
        };
        return e;
    }

    [Theory]
    [InlineData(ConsoleKey.Tab, '\t')]
    [InlineData(ConsoleKey.Enter, '\r')]
    public void Tab_and_enter_insert_the_best_path(ConsoleKey key, char c)
    {
        Assert.Equal("see @src/App.cs now", PathEditor([.. Type("see @app"), K(key, c), .. Type("now"), Enter]).ReadLine("> "));
        Assert.Equal("see @src/App.cs ", PathEditor([.. Type("see @sr"), K(ConsoleKey.DownArrow), K(key, c), Enter]).ReadLine("> "));
    }

    [Fact]
    public void Path_is_completed_in_the_middle_of_the_text()
    {
        var home = Enumerable.Repeat(K(ConsoleKey.LeftArrow), 4);
        Assert.Equal("a @README.md end", PathEditor([.. Type("a  end"), .. home, .. Type("@read"), K(ConsoleKey.Tab, '\t'), Enter]).ReadLine("> "));
    }

    [Fact]
    public void A_path_typed_in_full_or_a_closed_menu_leaves_enter_alone()
    {
        Assert.Equal("@README.md", PathEditor([.. Type("@README.md"), Enter]).ReadLine("> "));
        Assert.Equal("@app", PathEditor([.. Type("@app"), K(ConsoleKey.Escape, '\u001b'), Enter]).ReadLine("> "));
    }

    [Fact]
    public void Paths_are_asked_for_only_at_the_start_of_a_word()
    {
        var asked = new List<string>();
        Assert.Equal("me@app.x (@a) @zz", PathEditor([.. Type("me@app.x (@a) @zz"), Enter], asked).ReadLine("> "));
        Assert.Equal(["", "z", "zz"], asked);
    }

    [Fact]
    public void A_list_that_is_not_ready_is_asked_for_again()
    {
        var ready = false;
        var e = Editor([.. Type("@a"), K(ConsoleKey.Tab, '\t'), Enter]);
        e.PathCompleter = t => { if (t == "a" && !ready) { ready = true; return null; } return ready ? [new("@a.txt ")] : null; };
        Assert.Equal("@a.txt ", e.ReadLine("> "));
    }

    [Fact]
    public void Recalled_entry_that_ends_in_a_path_does_not_open_the_menu()
    {
        var up = K(ConsoleKey.UpArrow);
        var e = PathEditor([up, up, Enter]);
        e.History.Add("first"); e.History.Add("see @app");
        Assert.Equal("first", e.ReadLine("> "));
    }
}
