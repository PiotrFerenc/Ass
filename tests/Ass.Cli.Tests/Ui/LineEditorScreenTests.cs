using System.Collections.Concurrent;
using System.Text;
using Ass.Cli.Adapters;
using Ass.Cli.Ui;

namespace Ass.Cli.Tests.Ui;

/// <summary>What the editor's output looks like on a terminal of a given width, and how much of it is written.</summary>
public class LineEditorScreenTests
{
    /// <summary>Just enough of a terminal: wrapping at the last column (deferred, as real terminals do), CR, LF, cursor up/down/right, erase below.</summary>
    private sealed class Screen(int width) : TextWriter
    {
        private readonly List<char[]> _rows = [];
        private int _state;                 // 0 text, 1 after ESC, 2 inside CSI
        private readonly StringBuilder _arg = new();
        private bool _pendingWrap;

        public int Row { get; private set; }
        public int Col { get; private set; }
        public int Writes { get; private set; }
        public StringBuilder Raw { get; } = new();
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(string? value) { Writes++; Raw.Append(value); foreach (var c in value ?? "") Put(c); }
        public override void Write(char value) { Writes++; Raw.Append(value); Put(value); }

        public string[] Lines => _rows.Select(r => new string(r).TrimEnd()).ToArray();

        private char[] Line(int r)
        {
            while (_rows.Count <= r) _rows.Add(Enumerable.Repeat(' ', width).ToArray());
            return _rows[r];
        }

        private void Put(char c)
        {
            if (_state == 1) { _state = c == '[' ? 2 : 0; _arg.Clear(); return; }
            if (_state == 2)
            {
                if (c is >= '@' and <= '~') { Csi(c, _arg.Length == 0 ? 1 : int.Parse(_arg.ToString())); _state = 0; }
                else _arg.Append(c);
                return;
            }
            switch (c)
            {
                case '\u001b': _state = 1; return;
                case '\r': Col = 0; _pendingWrap = false; return;
                case '\n': Row++; _pendingWrap = false; Line(Row); return;   // line feed only: the editor must not rely on an implied CR
            }
            if (_pendingWrap) { Row++; Col = 0; _pendingWrap = false; }
            Line(Row)[Col] = c;
            if (Col == width - 1) _pendingWrap = true; else Col++;
        }

        private void Csi(char cmd, int n)
        {
            switch (cmd)
            {
                case 'A': Row = Math.Max(0, Row - n); _pendingWrap = false; break;
                case 'B': Row += n; Line(Row); _pendingWrap = false; break;
                case 'C': Col = Math.Min(width - 1, Col + n); _pendingWrap = false; break;
                case 'K': Array.Fill(Line(Row), ' ', Col, width - Col); break;
                case 'J':
                    Array.Fill(Line(Row), ' ', Col, width - Col);
                    for (var r = Row + 1; r < _rows.Count; r++) Array.Fill(_rows[r], ' ');
                    break;
            }
        }
    }

    /// <summary>Hands out keys one by one and runs a check before each (the output then shows the state after the previous key).</summary>
    private sealed class Keys(IReadOnlyList<ConsoleKeyInfo> keys, Action<int>? beforeKey = null) : IKeySource
    {
        private int _next;
        public ConsoleKeyInfo ReadKey() { beforeKey?.Invoke(_next); return keys[_next++]; }
    }

    private static ConsoleKeyInfo K(ConsoleKey k, char c = '\0', ConsoleModifiers m = 0) =>
        new(c, k, m.HasFlag(ConsoleModifiers.Shift), m.HasFlag(ConsoleModifiers.Alt), m.HasFlag(ConsoleModifiers.Control));

    private static ConsoleKeyInfo Ch(char c) => K(ConsoleKey.A, c);
    private static readonly ConsoleKeyInfo Enter = K(ConsoleKey.Enter, '\r');

    private static string[] Wrapped(string text, int width) =>
        text.Length == 0 ? [] : text.Chunk(width).Select(c => new string(c).TrimEnd()).ToArray();

    private static void AssertScreen(Screen screen, string prompt, string buffer, int pos, int width, string step)
    {
        var expected = Wrapped(prompt + buffer, width);
        var actual = screen.Lines;
        // rows below the text may exist (blank) after the line got shorter
        Assert.True(actual.Length >= expected.Length && actual.Skip(expected.Length).All(l => l.Length == 0) && actual.Take(expected.Length).SequenceEqual(expected),
            $"{step}: screen\n{string.Join('\n', actual)}\nexpected\n{string.Join('\n', expected)}");
        var cell = prompt.Length + pos;
        Assert.True(screen.Row == cell / width && screen.Col == cell % width, $"{step}: cursor at {screen.Row},{screen.Col}, expected {cell / width},{cell % width}");
    }

    [Theory]
    [InlineData(20, 1)]
    [InlineData(20, 2)]
    [InlineData(7, 3)]
    [InlineData(80, 4)]
    [InlineData(5, 5)]
    public void Long_lines_are_redrawn_correctly_over_several_rows(int width, int seed)
    {
        const string prompt = "> ";
        var rnd = new Random(seed);
        var keys = new List<ConsoleKeyInfo>();
        var states = new List<(string Buffer, int Pos, string Step)> { ("", 0, "start") };
        var buf = new StringBuilder();
        var pos = 0;
        for (var n = 0; n < 400; n++)
        {
            var roll = rnd.Next(100);
            string step;
            if (roll < 55 || buf.Length == 0 || n < 60)   // start by typing well past the first row
            {
                var c = (char)('a' + rnd.Next(26));
                buf.Insert(pos++, c); keys.Add(Ch(c)); step = $"insert {c}";
            }
            else if (roll < 65) { if (pos > 0) buf.Remove(--pos, 1); keys.Add(K(ConsoleKey.Backspace)); step = "backspace"; }
            else if (roll < 72) { if (pos < buf.Length) buf.Remove(pos, 1); keys.Add(K(ConsoleKey.Delete)); step = "delete"; }
            else if (roll < 82) { if (pos > 0) pos--; keys.Add(K(ConsoleKey.LeftArrow)); step = "left"; }
            else if (roll < 88) { if (pos < buf.Length) pos++; keys.Add(K(ConsoleKey.RightArrow)); step = "right"; }
            else if (roll < 92) { pos = 0; keys.Add(K(ConsoleKey.Home)); step = "home"; }
            else if (roll < 98) { pos = buf.Length; keys.Add(K(ConsoleKey.End)); step = "end"; }
            else { buf.Clear(); pos = 0; keys.Add(K(ConsoleKey.U, '\u0015', ConsoleModifiers.Control)); step = "ctrl+u"; }
            states.Add((buf.ToString(), pos, $"{n}: {step}"));
        }
        keys.Add(Enter);

        var screen = new Screen(width);
        var editor = new LineEditor(new Keys(keys, i => AssertScreen(screen, prompt, states[i].Buffer, states[i].Pos, width, states[i].Step)), screen, width: () => width);
        Assert.Equal(buf.ToString(), editor.ReadLine(prompt));
    }

    [Fact]
    public void Enter_in_the_middle_of_a_wrapped_line_leaves_the_cursor_below_the_text()
    {
        const int width = 10;
        var text = new string('x', 25);
        var screen = new Screen(width);
        var editor = new LineEditor(new Keys([.. text.Select(Ch), K(ConsoleKey.Home), Enter]), screen, width: () => width);
        Assert.Equal(text, editor.ReadLine("> "));
        Assert.Equal(Wrapped("> " + text, width), screen.Lines.Take(3));
        Assert.Equal(3, screen.Row);
    }

    [Fact]
    public void History_entry_shorter_than_the_wrapped_draft_erases_the_leftover_rows()
    {
        const int width = 10;
        var h = new InputHistory();
        h.Add("short");
        var screen = new Screen(width);
        var keys = new Keys([.. new string('y', 30).Select(Ch), K(ConsoleKey.UpArrow), Enter],
            i => { if (i == 31) AssertScreen(screen, "> ", "short", 5, width, "after up"); });
        Assert.Equal("short", new LineEditor(keys, screen, h, () => width).ReadLine("> "));
    }

    [Fact]
    public void Typing_at_the_end_writes_only_the_typed_character()
    {
        var screen = new Screen(200);
        var editor = new LineEditor(new Keys([.. "hello world".Select(Ch), Enter]), screen, width: () => 200);
        Assert.Equal("hello world", editor.ReadLine("> "));
        Assert.Equal("> hello world\n", screen.Raw.ToString());
    }

    [Fact]
    public void Pasting_a_long_text_writes_each_character_once()
    {
        var text = string.Concat(Enumerable.Range(0, 300).Select(i => (char)('a' + i % 26)));
        var screen = new Screen(40);
        var editor = new LineEditor(new Keys([.. text.Select(Ch), Enter]), screen, width: () => 40);
        Assert.Equal(text, editor.ReadLine("> "));
        Assert.True(screen.Raw.Length < text.Length + 40, $"wrote {screen.Raw.Length} characters for {text.Length} typed");
        Assert.Equal(Wrapped("> " + text, 40), screen.Lines.Take(8));
    }

    [Fact]
    public void A_redraw_is_a_single_write()
    {
        var screen = new Screen(80);
        var writes = new List<int>();
        var keys = new Keys([.. "abc".Select(Ch), K(ConsoleKey.LeftArrow), Ch('x'), K(ConsoleKey.Backspace), K(ConsoleKey.Home), Enter], _ => writes.Add(screen.Writes));
        Assert.Equal("abc", new LineEditor(keys, screen, width: () => 80).ReadLine("> "));
        // prompt, then exactly one write per key: three typed characters, cursor left, insert in the middle, backspace, home
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], writes);
    }

    // ---- paste: keys that are already waiting are applied before the line is drawn ----

    /// <summary>
    /// Keys of which some arrive in a burst: <paramref name="waiting"/> says whether key i is already there when the editor asks
    /// (a pasted character is, a typed one is not). The check before each key sees the output after the previous one.
    /// </summary>
    private sealed class BurstKeys(IReadOnlyList<ConsoleKeyInfo> keys, Func<int, bool> waiting, Action<int>? beforeKey = null) : IKeySource
    {
        private int _next;
        public ConsoleKeyInfo ReadKey() { beforeKey?.Invoke(_next); return keys[_next++]; }
        public bool KeyAvailable => _next < keys.Count && waiting(_next);
    }

    [Fact]
    public void Pasting_into_the_middle_of_a_line_redraws_once()
    {
        const int width = 40;
        const string prompt = "> ";
        var paste = string.Concat(Enumerable.Range(0, 300).Select(i => (char)('a' + i % 26)));
        // "hello world" typed, the cursor moved back before "world", then the paste and Enter arrive together
        ConsoleKeyInfo[] typed = [.. "hello world".Select(Ch), .. Enumerable.Repeat(K(ConsoleKey.LeftArrow), 5)];
        var screen = new Screen(width);
        var writes = new List<int>();
        var lengths = new List<int>();
        var keys = new BurstKeys([.. typed, .. paste.Select(Ch), Enter], i => i > typed.Length,
            i =>
            {
                writes.Add(screen.Writes); lengths.Add(screen.Raw.Length);
                if (i == typed.Length) AssertScreen(screen, prompt, "hello world", 6, width, "before the paste");
            });
        var expected = "hello " + paste + "world";
        Assert.Equal(expected, new LineEditor(keys, screen, width: () => width).ReadLine(prompt));

        var first = typed.Length;               // index of the first pasted key
        var enter = first + paste.Length;       // index of Enter
        Assert.Equal(writes[first], writes[enter]);                       // nothing is written while the paste is taken in
        Assert.Equal(Wrapped(prompt + expected, width), screen.Lines.Take(8));
        // One redraw for the paste (plus the one Enter makes to leave the cursor at the end), not one per character.
        var written = screen.Raw.Length - lengths[first];
        Assert.True(written < 3 * (expected.Length + prompt.Length) + 100, $"wrote {written} characters for a paste of {paste.Length}");
    }

    [Fact]
    public void Pasted_text_is_on_screen_as_soon_as_no_key_is_waiting()
    {
        const int width = 20;
        const string prompt = "> ";
        var screen = new Screen(width);
        var writes = new List<int>();
        // "abc", Home, then "xyz" pasted (y and z are waiting when x and y are handled), then the user waits and types "!"
        ConsoleKeyInfo[] all = [.. "abc".Select(Ch), K(ConsoleKey.Home), .. "xyz".Select(Ch), Ch('!'), Enter];
        var keys = new BurstKeys(all, i => i is 5 or 6, i =>
        {
            writes.Add(screen.Writes);
            if (i == 7) AssertScreen(screen, prompt, "xyzabc", 3, width, "after the paste");
            if (i == 8) AssertScreen(screen, prompt, "xyz!abc", 4, width, "after typing");
        });
        Assert.Equal("xyz!abc", new LineEditor(keys, screen, width: () => width).ReadLine(prompt));
        Assert.Equal(writes[4], writes[6]);          // x and y: nothing written
        Assert.Equal(writes[6] + 1, writes[7]);      // z: the one redraw
    }

    [Fact]
    public void Pasting_a_slash_command_asks_the_completer_once_and_shows_the_menu()
    {
        const int width = 40;
        var asked = new List<string>();
        var screen = new Screen(width);
        string[]? afterPaste = null;
        var writes = new List<int>();
        ConsoleKeyInfo[] all = [.. "/commit".Select(Ch), Enter];
        var keys = new BurstKeys(all, i => i is > 0 and < 7, i => { writes.Add(screen.Writes); if (i == 7) afterPaste = screen.Lines; });
        var editor = new LineEditor(keys, screen, width: () => width) { Completer = t => { asked.Add(t); return [new("/commit ", "commit all changes")]; } };
        Assert.Equal("/commit", editor.ReadLine("> "));
        Assert.Equal(["/commit"], asked);                                 // not once per pasted prefix
        Assert.Equal(["> /commit", "  /commit  commit all changes"], afterPaste!);
        Assert.Equal(writes[0] + 1, writes[7]);                           // prompt, then one redraw for the whole paste
    }

    [Fact]
    public void Enter_in_a_paste_submits_what_came_before_it_and_draws_it_first()
    {
        const int width = 20;
        var screen = new Screen(width);
        // everything is waiting from the start: "ab", Home, then "xy" and Enter in one burst
        var keys = new BurstKeys([.. "ab".Select(Ch), K(ConsoleKey.Home), .. "xy".Select(Ch), Enter], _ => true);
        Assert.Equal("xyab", new LineEditor(keys, screen, width: () => width).ReadLine("> "));
        Assert.Equal("> xyab", screen.Lines[0]);
        Assert.Equal(1, screen.Row);                                       // the cursor went below the line
    }

    [Fact]
    public void Backspace_and_delete_belong_to_the_burst()
    {
        const int width = 20;
        const string prompt = "> ";
        var screen = new Screen(width);
        var writes = new List<int>();
        // "abcd", two left; then in one burst: x, Backspace, y, Delete, Delete, Delete (the last has nothing to delete), then Enter typed
        ConsoleKeyInfo[] all = [.. "abcd".Select(Ch), K(ConsoleKey.LeftArrow), K(ConsoleKey.LeftArrow),
            Ch('x'), K(ConsoleKey.Backspace), Ch('y'), K(ConsoleKey.Delete), K(ConsoleKey.Delete), K(ConsoleKey.Delete), Enter];
        var keys = new BurstKeys(all, i => i is >= 7 and <= 11, i =>
        {
            writes.Add(screen.Writes);
            if (i == 12) AssertScreen(screen, prompt, "aby", 3, width, "after the burst");
        });
        Assert.Equal("aby", new LineEditor(keys, screen, width: () => width).ReadLine(prompt));
        Assert.Equal(writes[6], writes[11]);         // silent up to the last key of the burst ...
        Assert.Equal(writes[6] + 1, writes[12]);     // ... which draws the line although it changed nothing itself
    }

    [Fact]
    public void History_key_ends_the_burst_and_sees_the_pasted_text_as_the_draft()
    {
        const int width = 30;
        const string prompt = "> ";
        var h = new InputHistory();
        h.Add("older");
        var screen = new Screen(width);
        // "ab", Home, then "xy", Up and Down all waiting
        ConsoleKeyInfo[] all = [.. "ab".Select(Ch), K(ConsoleKey.Home), .. "xy".Select(Ch), K(ConsoleKey.UpArrow), K(ConsoleKey.DownArrow), Enter];
        var keys = new BurstKeys(all, i => i is >= 3 and <= 6, i =>
        {
            if (i == 6) AssertScreen(screen, prompt, "older", 5, width, "after up");
            if (i == 7) AssertScreen(screen, prompt, "xyab", 4, width, "after down");
        });
        Assert.Equal("xyab", new LineEditor(keys, screen, h, () => width).ReadLine(prompt));
    }

    [Fact]
    public void Tab_after_a_pasted_prefix_completes_from_the_pasted_text()
    {
        var asked = new List<string>();
        // "/co" and Tab arrive together: the candidates must be those of "/co", not of what was on screen before the paste
        var keys = new BurstKeys([.. "/co".Select(Ch), K(ConsoleKey.Tab, '\t'), Enter], _ => true);
        var editor = new LineEditor(keys, new StringWriter())
        {
            Completer = t => { asked.Add(t); return t.StartsWith("/co", StringComparison.Ordinal) ? [new("/commit ", "")] : [new("/a ", ""), new("/b ", "")]; },
        };
        Assert.Equal("/commit ", editor.ReadLine("> "));
        Assert.Equal(["/co", "/commit "], asked);
    }

    [Fact]
    public void Escape_sequence_and_ctrl_keys_end_the_burst()
    {
        var toggles = 0;
        var screen = new Screen(40);
        string[]? atToggle = null;
        // "ab", Home, then in one burst: "x", ESC [ Z (Shift+Tab), "y", Ctrl+U, "z"
        ConsoleKeyInfo[] all = [.. "ab".Select(Ch), K(ConsoleKey.Home), Ch('x'), K(ConsoleKey.Escape, '\u001b'), Ch('['), Ch('Z'), Ch('y'),
            K(ConsoleKey.U, '\u0015', ConsoleModifiers.Control), Ch('z'), Enter];
        var editor = new LineEditor(new BurstKeys(all, _ => true), screen, width: () => 40);
        editor.OnToggleMode = () => { toggles++; atToggle = screen.Lines; };
        Assert.Equal("z", editor.ReadLine("> "));
        Assert.Equal(1, toggles);
        Assert.Equal(["> xab"], atToggle!);                                 // the pasted "x" was drawn before the mode changed
        Assert.Equal("> z", screen.Lines[0]);
    }

    [Theory]
    [InlineData(20, 11)]
    [InlineData(7, 12)]
    [InlineData(80, 13)]
    [InlineData(5, 14)]
    public void Bursts_of_any_keys_leave_the_same_screen_as_typing(int width, int seed)
    {
        const string prompt = "> ";
        var rnd = new Random(seed);
        var keys = new List<ConsoleKeyInfo>();
        var waiting = new List<bool>();
        var states = new List<(string Buffer, int Pos, string Step)> { ("", 0, "start") };
        var buf = new StringBuilder();
        var pos = 0;
        var burst = 0;
        for (var n = 0; n < 600; n++)
        {
            // key n is waiting when it belongs to a burst that started earlier
            waiting.Add(burst > 0);
            if (burst > 0) burst--;
            else if (rnd.Next(4) == 0) burst = rnd.Next(1, 40);
            var roll = rnd.Next(100);
            string step;
            if (roll < 60 || buf.Length == 0 || n < 40)
            {
                var c = (char)('a' + rnd.Next(26));
                buf.Insert(pos++, c); keys.Add(Ch(c)); step = $"insert {c}";
            }
            else if (roll < 70) { if (pos > 0) buf.Remove(--pos, 1); keys.Add(K(ConsoleKey.Backspace)); step = "backspace"; }
            else if (roll < 77) { if (pos < buf.Length) buf.Remove(pos, 1); keys.Add(K(ConsoleKey.Delete)); step = "delete"; }
            else if (roll < 85) { if (pos > 0) pos--; keys.Add(K(ConsoleKey.LeftArrow)); step = "left"; }
            else if (roll < 90) { if (pos < buf.Length) pos++; keys.Add(K(ConsoleKey.RightArrow)); step = "right"; }
            else if (roll < 94) { pos = 0; keys.Add(K(ConsoleKey.Home)); step = "home"; }
            else if (roll < 99) { pos = buf.Length; keys.Add(K(ConsoleKey.End)); step = "end"; }
            else { buf.Clear(); pos = 0; keys.Add(K(ConsoleKey.U, '\u0015', ConsoleModifiers.Control)); step = "ctrl+u"; }
            states.Add((buf.ToString(), pos, $"{n}: {step}"));
        }
        keys.Add(Enter);
        waiting.Add(false);

        var screen = new Screen(width);
        var checkedStates = 0;
        // Whenever the editor is about to wait for a key, the screen shows the text and the cursor as they are.
        var source = new BurstKeys(keys, i => waiting[i], i =>
        {
            if (waiting[i]) return;
            checkedStates++;
            AssertScreen(screen, prompt, states[i].Buffer, states[i].Pos, width, states[i].Step);
        });
        Assert.Equal(buf.ToString(), new LineEditor(source, screen, width: () => width).ReadLine(prompt));
        Assert.InRange(checkedStates, 50, 400);
    }

    [Fact]
    public void Completer_is_asked_only_for_changed_text_that_starts_with_a_slash()
    {
        var asked = new List<string>();
        var editor = new LineEditor(new Keys([
            .. "hello".Select(Ch), K(ConsoleKey.LeftArrow), K(ConsoleKey.RightArrow), K(ConsoleKey.U, '\u0015', ConsoleModifiers.Control),
            .. "/a".Select(Ch), K(ConsoleKey.LeftArrow), K(ConsoleKey.RightArrow), K(ConsoleKey.Home), K(ConsoleKey.End),
            K(ConsoleKey.DownArrow), K(ConsoleKey.DownArrow), K(ConsoleKey.UpArrow), Enter, Enter]), new StringWriter());
        editor.Completer = t => { asked.Add(t); return [new("/aa ", "first"), new("/ab ", "second")]; };
        Assert.Equal("/aa ", editor.ReadLine("> "));
        Assert.Equal(["/", "/a", "/aa "], asked);
    }

    [Fact]
    public void Menu_is_drawn_below_a_wrapped_line_and_removed_on_enter()
    {
        const int width = 12;
        var text = "/" + new string('a', 15);
        var screen = new Screen(width);
        string[]? withMenu = null;
        var keys = new Keys([.. text.Select(Ch), Enter], i => { if (i == text.Length) withMenu = screen.Lines; });
        var editor = new LineEditor(keys, screen, width: () => width) { Completer = _ => [new("/one ", "1"), new("/two ", "2")] };
        Assert.Equal(text, editor.ReadLine("> "));
        Assert.Equal([.. Wrapped("> " + text, width), "  /one  1", "  /two  2"], withMenu!);
        Assert.Equal(Wrapped("> " + text, width), screen.Lines.Where(l => l.Length > 0));
    }

    [Fact]
    public void Lines_are_shown_below_each_other_and_a_removed_line_is_erased()
    {
        const int width = 20;
        var h = new InputHistory();
        h.Add("x"); h.Add("one\ntwo\n" + new string('w', 20));
        var screen = new Screen(width);
        string[]? recalled = null;
        var cursor = (0, 0);
        ConsoleKeyInfo up = K(ConsoleKey.UpArrow);
        var keys = new Keys([up, up, up, up, Enter], i =>
        {
            if (i == 1) recalled = screen.Lines;
            if (i == 2) cursor = (screen.Row, screen.Col);
        });
        Assert.Equal("x", new LineEditor(keys, screen, h, () => width).ReadLine("> "));
        Assert.Equal(["> one", "... two", "... " + new string('w', 16), "wwww"], recalled!);
        Assert.Equal((1, 7), cursor);
        Assert.Equal(["> x"], screen.Lines.Where(l => l.Length > 0));
    }

    [Fact]
    public void Entry_taller_than_the_terminal_shows_the_part_around_the_cursor()
    {
        const int width = 20;
        var h = new InputHistory();
        h.Add(string.Join('\n', Enumerable.Range(1, 30)));
        var screen = new Screen(width);
        var highest = 0;
        string[]? bottom = null, top = null;
        var up = K(ConsoleKey.UpArrow);
        var keys = new Keys([.. Enumerable.Repeat(up, 30), Enter], i =>
        {
            highest = Math.Max(highest, screen.Lines.Length);
            if (i == 1) bottom = screen.Lines;
            if (i == 30) top = screen.Lines;
        });
        new LineEditor(keys, screen, h, () => width, () => 7).ReadLine("> ");
        Assert.Equal(["... 26", "... 27", "... 28", "... 29", "... 30"], bottom!);
        Assert.Equal(["> 1", "... 2", "... 3", "... 4", "... 5"], top!);
        Assert.Equal(5, highest);
    }

    [Fact]
    public void Cursor_is_placed_by_cells_not_characters()
    {
        // three wide characters, an emoji of two chars, a combining accent: 2 + 6 + 2 + 1 cells
        const string text = "\u65e5\u672c\u8a9e\U0001F600e\u0301";
        var layout = InputLayout.Build("> ", "... ", text, text.Length, 80, _ => null);
        Assert.Equal(11, layout.CursorCol);
        // a wide character does not fit in the last column: it starts the next row, and so does the cursor before it
        layout = InputLayout.Build("> ", "... ", "abc\u65e5", 3, 6, _ => null);
        Assert.Equal(["> abc ", "\u65e5"], layout.Rows.Select(r => r.Text));
        Assert.Equal((1, 0), (layout.CursorRow, layout.CursorCol));

        var editor = new LineEditor(new Keys([.. text.Select(Ch), K(ConsoleKey.Backspace), K(ConsoleKey.Backspace), K(ConsoleKey.LeftArrow), Ch('x'), Enter]), new StringWriter());
        Assert.Equal("\u65e5\u672cx\u8a9e", editor.ReadLine("> "));
    }

    [Fact]
    public void Nothing_below_the_entry_is_erased()
    {
        // the status bar is on the last row of the terminal: "erase to the end of the screen" would take it away
        var screen = new Screen(40);
        var editor = new LineEditor(new Keys([.. "/a".Select(Ch), K(ConsoleKey.Home), Enter]), screen, width: () => 40) { Completer = _ => [new("/aa ", "")] };
        editor.ReadLine("> ");
        Assert.DoesNotContain("\u001b[J", screen.Raw.ToString());
    }

    [Fact]
    public void Search_shows_the_entry_found_and_restores_the_prompt()
    {
        var h = new InputHistory();
        h.Add("build all");
        var screen = new Screen(40);
        var seen = new List<string>();
        var keys = new Keys([K(ConsoleKey.R, '\u0012', ConsoleModifiers.Control), .. "all".Select(Ch), Enter, Enter], _ => seen.Add(screen.Lines.FirstOrDefault() ?? ""));
        Assert.Equal("build all", new LineEditor(keys, screen, h, () => 40).ReadLine("> "));
        Assert.Equal(["> ", "(search) :", "(search) a: build all", "(search) al: build all", "(search) all: build all", "> build all"], seen.Select((s, i) => i == 0 ? "> " : s));
    }

    [Fact]
    public void Prompt_length_ignores_ansi_sequences()
    {
        Assert.Equal(2, LineEditor.VisibleLength("\u001b[1;32m> \u001b[0m"));
        Assert.Equal(4, LineEditor.VisibleLength("... "));
    }

    // ---- cancellation: one reader at a time ----

    /// <summary>A console stand-in: ReadKey blocks until a key is pushed and records how many readers wait at once.</summary>
    private sealed class BlockingConsole
    {
        private readonly BlockingCollection<ConsoleKeyInfo> _keys = [];
        private int _readers;
        public int MaxConcurrentReaders;
        public int Reads;

        public void Push(params ConsoleKeyInfo[] keys) { foreach (var k in keys) _keys.Add(k); }

        public ConsoleKeyInfo ReadKey()
        {
            var now = Interlocked.Increment(ref _readers);
            InterlockedMax(ref MaxConcurrentReaders, now);
            Interlocked.Increment(ref Reads);
            try { return _keys.Take(); }
            finally { Interlocked.Decrement(ref _readers); }
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), "condition not reached in time");
    }

    [Fact]
    public async Task Cancelled_read_hands_its_pending_key_read_to_the_next_caller()
    {
        var console = new BlockingConsole();
        var source = new HandoffKeySource(console.ReadKey);
        using var cts = new CancellationTokenSource();
        var first = Task.Run(() => source.ReadKey(cts.Token));
        await WaitUntil(() => console.Reads == 1);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.True(source.HasPendingRead);

        var second = Task.Run(() => source.ReadKey(CancellationToken.None));
        await Task.Delay(50);
        console.Push(Ch('k'));
        Assert.Equal('k', (await second).KeyChar);
        Assert.Equal(1, console.Reads);                  // the abandoned read was reused, not doubled
        Assert.Equal(1, console.MaxConcurrentReaders);
        Assert.False(source.HasPendingRead);
    }

    [Fact]
    public async Task Key_source_never_asks_the_console_while_an_abandoned_read_is_waiting()
    {
        var console = new BlockingConsole();
        var asked = 0;
        var waiting = false;
        var source = new HandoffKeySource(console.ReadKey, () => { asked++; return waiting; });
        Assert.False(source.KeyAvailable);
        waiting = true;
        Assert.True(source.KeyAvailable);                 // nothing in flight: the console decides
        Assert.Equal(2, asked);

        using var cts = new CancellationTokenSource();
        var first = Task.Run(() => source.ReadKey(cts.Token));
        await WaitUntil(() => console.Reads == 1);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(source.KeyAvailable);                // a read is blocked: asking the console would block behind it
        Assert.Equal(2, asked);

        console.Push(Ch('k'));
        await WaitUntil(() => !source.HasPendingRead);
        Assert.True(source.KeyAvailable);                 // the abandoned read has its key
        Assert.Equal(2, asked);
        Assert.Equal('k', source.ReadKey().KeyChar);
        Assert.True(source.KeyAvailable);                 // back to the console
        Assert.Equal(3, asked);

        // A reader other than the console, with nobody to ask: never available.
        Assert.False(new HandoffKeySource(console.ReadKey).KeyAvailable);
    }

    [Fact]
    public async Task Next_prompt_receives_every_key_after_a_cancelled_prompt()
    {
        var console = new BlockingConsole();
        var output = new StringWriter();
        var reader = new ConsoleLineReader(null, null, new HandoffKeySource(console.ReadKey), output, () => null);

        using var cts = new CancellationTokenSource();
        var cancelled = reader.ReadAsync("message: ", cts.Token);
        console.Push(Ch('a'), Ch('b'));                   // typed into the prompt that is about to be cancelled
        await WaitUntil(() => console.Reads == 3);        // both consumed, a third read is blocked
        cts.Cancel();
        Assert.Null(await cancelled);                     // returns promptly; its text is dropped

        var next = reader.ReadAsync("> ", CancellationToken.None);
        await Task.Delay(50);
        console.Push([.. "hello".Select(Ch), Enter]);
        Assert.Equal("hello", await next);                // nothing was eaten by the first prompt's reader
        Assert.Equal(1, console.MaxConcurrentReaders);
        Assert.Equal(3 + 5, console.Reads);
    }

    [Fact]
    public async Task Redirected_input_keeps_one_pending_line_read_across_a_cancellation()
    {
        var lines = new BlockingCollection<string>();
        var readers = 0;
        var maxReaders = 0;
        string? ReadLine()
        {
            maxReaders = Math.Max(maxReaders, Interlocked.Increment(ref readers));
            try { return lines.Take(); }
            finally { Interlocked.Decrement(ref readers); }
        }
        var reader = new ConsoleLineReader(null, null, null, new StringWriter(), ReadLine);
        using var cts = new CancellationTokenSource();
        var cancelled = reader.ReadAsync("> ", cts.Token);
        await WaitUntil(() => readers == 1);
        cts.Cancel();
        Assert.Null(await cancelled);

        var next = reader.ReadAsync("> ", CancellationToken.None);
        await Task.Delay(50);
        lines.Add("the line");
        Assert.Equal("the line", await next);
        Assert.Equal(1, maxReaders);
    }
}
