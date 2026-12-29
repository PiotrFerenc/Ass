using System.Globalization;
using System.Text;

namespace Ass.Cli.Ui;

/// <summary>Abstraction over key input so the editor can be tested.</summary>
public interface IKeySource
{
    ConsoleKeyInfo ReadKey();

    /// <summary>Reads a key, giving up with <see cref="OperationCanceledException"/> when the token is cancelled (sources that cannot be interrupted ignore it).</summary>
    ConsoleKeyInfo ReadKey(CancellationToken ct) => ReadKey();

    /// <summary>
    /// True when the next <see cref="ReadKey()"/> would return at once, as in the middle of a paste. The editor uses it to apply all
    /// waiting keys before it redraws. A source that cannot tell answers false, which only means a redraw after every key.
    /// </summary>
    bool KeyAvailable => false;
}

public sealed class ConsoleKeySource : IKeySource
{
    public ConsoleKeyInfo ReadKey() => Console.ReadKey(intercept: true);

    public bool KeyAvailable => ConsoleKeys.Available();
}

internal static class ConsoleKeys
{
    /// <summary><see cref="Console.KeyAvailable"/>, false where the console cannot say (redirected input, no terminal).</summary>
    public static bool Available()
    {
        try { return Console.KeyAvailable; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException) { return false; }
    }
}

/// <summary>
/// Makes a blocking key read cancellable without ever having two reads in flight. The blocking read runs on a worker; a caller that
/// is cancelled stops waiting, and the read it left behind is handed to the next caller, which therefore receives the next key.
/// (A blocked <see cref="Console.ReadKey()"/> cannot be interrupted, so the alternative is a second reader competing for the keys.)
/// </summary>
public sealed class HandoffKeySource : IKeySource
{
    private readonly Func<ConsoleKeyInfo> _read;
    private readonly Func<bool> _available;
    private readonly object _lock = new();
    private Task<ConsoleKeyInfo>? _pending;

    /// <param name="read">The blocking read; null reads the console.</param>
    /// <param name="available">Whether <paramref name="read"/> would return at once; null asks the console when the console is read, and answers false for another reader.</param>
    public HandoffKeySource(Func<ConsoleKeyInfo>? read = null, Func<bool>? available = null)
    {
        _read = read ?? (() => Console.ReadKey(intercept: true));
        _available = available ?? (read is null ? ConsoleKeys.Available : () => false);
    }

    /// <summary>True while a read left behind by a cancelled caller is still waiting for a key.</summary>
    public bool HasPendingRead { get { lock (_lock) return _pending is { IsCompleted: false }; } }

    /// <summary>
    /// A read left behind by a cancelled caller decides on its own: its key is there once it has completed, and while it still waits
    /// the console is not asked at all (it serialises its readers, so the question would block behind that read until a key arrives).
    /// </summary>
    public bool KeyAvailable
    {
        get
        {
            lock (_lock) if (_pending is { } pending) return pending.IsCompleted;
            return _available();
        }
    }

    public ConsoleKeyInfo ReadKey() => ReadKey(CancellationToken.None);

    public ConsoleKeyInfo ReadKey(CancellationToken ct)
    {
        Task<ConsoleKeyInfo> read;
        lock (_lock) read = _pending ??= Task.Run(_read);
        if (!read.IsCompleted) Task.WaitAny([read], ct);   // throws when cancelled; the read stays in flight for the next caller
        lock (_lock) if (ReferenceEquals(_pending, read)) _pending = null;
        return read.GetAwaiter().GetResult();
    }
}

/// <summary>One Tab-completion candidate: the replacement text (the full line for a command, "@path " for a path) plus a short description shown in the menu.</summary>
public sealed record CompletionItem(string Value, string Hint = "");

/// <summary>
/// Editor for one entry of one or more lines: cursor movement, history (up/down, Ctrl+R search), completion menu, bracketed paste. A line
/// break is typed with a trailing backslash and Enter, Shift+Enter or Alt+Enter. A character typed at the end of the entry is written on
/// its own; every other change redraws the entry with one write, and when more keys are already waiting (a paste) the text changes are
/// all applied first and drawn once. With a known terminal size the editor follows the entry over the rows it wraps to and shows
/// only the part around the cursor when it is taller than the terminal.
/// </summary>
public sealed class LineEditor
{
    private const string BracketedPasteOn = "\x1b[?2004h", BracketedPasteOff = "\x1b[?2004l";
    private const string PasteEnd = "\x1b[201~";

    /// <summary>A paste with more lines or characters than this is shown as a placeholder.</summary>
    internal const int MaxPastedLines = 5, MaxPastedLength = 1000;

    private readonly IKeySource _keys;
    private readonly TextWriter _out;
    private readonly Func<int>? _width;
    private readonly Func<int>? _height;
    private volatile bool _pasteModeOn;

    /// <param name="width">Current terminal width in columns; null or a value below 2 means unknown (a line is treated as one row).</param>
    /// <param name="height">Current terminal height in rows; null or a value below 1 means unknown (every row is drawn).</param>
    public LineEditor(IKeySource keys, TextWriter output, InputHistory? history = null, Func<int>? width = null, Func<int>? height = null)
    {
        _keys = keys;
        _out = output;
        _width = width;
        _height = height;
        History = history ?? new InputHistory();
    }

    public InputHistory History { get; }
    public string ContinuationPrompt { get; set; } = "... ";

    /// <summary>Invoked on Shift+Tab (also the raw ESC [ Z sequence). The typed text is left untouched.</summary>
    public Action? OnToggleMode { get; set; }

    /// <summary>
    /// Tab completion: given the current text, returns the full candidate lines (empty when nothing applies). Asked only for text
    /// that starts with "/", and only when the text has changed.
    /// </summary>
    public Func<string, IReadOnlyList<CompletionItem>>? Completer { get; set; }

    /// <summary>
    /// Completion of "@path" at the start of a word: given the text after "@", returns the replacements of the whole word, best first,
    /// or null when they are not known yet (asked again at the next key).
    /// </summary>
    public Func<string, IReadOnlyList<CompletionItem>?>? PathCompleter { get; set; }

    /// <summary>Most candidates shown at once in the menu below the line.</summary>
    public int MaxMenuItems { get; set; } = 8;

    /// <summary>
    /// Asks the terminal to mark pasted text (ESC[200~ ... ESC[201~) while an entry is read, so that a line break in it is told from
    /// Enter. Only for a terminal that understands ANSI sequences.
    /// </summary>
    public bool BracketedPaste { get; set; }

    /// <summary>Text the next entry starts with, as if it had been typed; used once.</summary>
    public string? InitialText { get; set; }

    /// <summary>
    /// Reads one (possibly multi-line) entry. Returns null on Ctrl+D at an empty line (EOF). Throws
    /// <see cref="OperationCanceledException"/> when the token is cancelled while waiting for a key.
    /// </summary>
    public string? ReadLine(string prompt, CancellationToken ct = default)
    {
        if (BracketedPaste) { _pasteModeOn = true; _out.Write(BracketedPasteOn); }
        try { return new Entry(this, prompt, ct).Read(); }
        finally { EndPasteMode(); }
    }

    /// <summary>Takes the paste marking back if a read has it switched on: also for a process that ends while the read is waiting.</summary>
    internal void EndPasteMode()
    {
        if (!_pasteModeOn) return;
        _pasteModeOn = false;
        _out.Write(BracketedPasteOff);
        _out.Flush();
    }

    private static int Known(Func<int>? size, int min)
    {
        var n = size?.Invoke() ?? 0;
        return n >= min ? n : int.MaxValue;
    }

    /// <summary>Number of terminal cells the prompt takes: its characters without ANSI control sequences.</summary>
    internal static int VisibleLength(string text) => StripAnsi(text).EnumerateRunes().Sum(InputLayout.Cells);

    internal static string StripAnsi(string text)
    {
        if (!text.Contains('\x1b')) return text;
        var sb = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                i += 2;
                while (i < text.Length && (text[i] < '@' || text[i] > '~')) i++;
                continue;
            }
            sb.Append(text[i]);
        }
        return sb.ToString();
    }

    /// <summary>The state of one <see cref="ReadLine"/>.</summary>
    private sealed class Entry(LineEditor editor, string prompt, CancellationToken ct)
    {
        // Collapsed pastes are single characters of the buffer, so moving over and deleting one needs no special case. These are Unicode
        // noncharacters, which no text may contain (they are dropped from the input); there are 32 of them.
        private const char FirstPaste = '\uFDD0';
        private const int MaxPastes = 32;

        /// <summary>A longer word before the cursor is not looked at as "@path"; it keeps typing in a huge word cheap.</summary>
        private const int MaxPathWord = 300;

        private readonly IKeySource _keys = editor._keys;
        private readonly TextWriter _out = editor._out;
        private readonly InputHistory _history = editor.History;
        private readonly StringBuilder _buf = new();
        private readonly List<string> _pastes = [];
        private int _pos;
        private int _histIndex = editor.History.Items.Count;
        private string _draft = "";
        private Search? _search;

        // What is on screen, counted from the first row drawn.
        private int _row;
        private int _col;
        private int _drawnRows = 1;    // with the menu
        private int _top;              // first row of the entry that is shown (it may be taller than the terminal)
        private int _menuLines;
        private bool _stale;           // the text changed but was not drawn: more keys were waiting (see Edited)

        private string? _menuKey;      // the text the candidates were asked for
        private int _menuStart;        // where in the buffer the text they replace starts
        private bool _pathMenu;
        private IReadOnlyList<CompletionItem> _candidates = [];
        private IReadOnlyList<CompletionItem> _items = [];
        private int _sel = -1;
        private bool _menuOff;
        private string? _dismissed;    // the text whose menu was closed with Esc

        /// <summary>Ctrl+R: the text looked for, the history entry found (-1: none) and what to return to on Esc.</summary>
        private sealed record Search(string Query, int Index, int Pos, string SavedText, int SavedPos);

        public string? Read()
        {
            _col = VisibleLength(prompt);
            if (_col >= Known(editor._width, 2)) Redraw();
            else { _out.Write(prompt); _out.Flush(); }
            if (editor.InitialText is { Length: > 0 } initial)
            {
                editor.InitialText = null;
                Insert(initial);
            }

            ConsoleKeyInfo? replay = null;
            while (true)
            {
                var k = replay ?? _keys.ReadKey(ct);
                replay = null;
                if (_search is not null && SearchKey(k)) continue;
                // Everything but a plain text change looks at what is on screen (the menu, the selection) or leaves the line, so the text
                // collected from a paste is drawn before such a key is handled.
                if (_stale && !EditsTextOnly(k)) Redraw();
                if (k.Key == ConsoleKey.Escape) { replay = Escape(); continue; }
                if (k.Key == ConsoleKey.Tab)
                {
                    if (k.Modifiers.HasFlag(ConsoleModifiers.Shift)) ToggleMode();
                    else Complete();
                    continue;
                }
                if (k.Key == ConsoleKey.Enter)
                {
                    if (_sel >= 0 && _items.Count > 0) Accept(_items[_sel]);
                    else if (k.Modifiers.HasFlag(ConsoleModifiers.Shift) || k.Modifiers.HasFlag(ConsoleModifiers.Alt)) Insert("\n");
                    else if (_buf.Length > 0 && _buf[^1] == '\\') { _buf[^1] = '\n'; _pos = _buf.Length; Redraw(); }
                    else
                    {
                        Leave();
                        var text = Expanded();
                        _history.Add(text);
                        return text;
                    }
                    continue;
                }
                // AltGr arrives as Ctrl+Alt on Windows and types a character, so it is not a shortcut.
                var alt = k.Modifiers.HasFlag(ConsoleModifiers.Alt);
                var ctrl = k.Modifiers.HasFlag(ConsoleModifiers.Control) && !alt;
                if (ctrl && k.Key == ConsoleKey.D)
                {
                    if (_buf.Length == 0) { _out.Write('\n'); return null; }
                    if (_pos == _buf.Length && _buf[^1] == '\n') { Leave(); return Expanded(); }   // end of input on an empty continuation line
                    continue;
                }
                if (ctrl && Shortcut(k.Key)) continue;
                if (alt && !k.Modifiers.HasFlag(ConsoleModifiers.Control) && AltShortcut(k.Key, k.KeyChar)) continue;
                switch (k.Key)
                {
                    case ConsoleKey.Backspace: Remove(Previous(_pos), _pos); continue;
                    case ConsoleKey.Delete: Remove(_pos, Next(_pos)); continue;
                    case ConsoleKey.LeftArrow: if (_pos > 0) MoveTo(Previous(_pos)); continue;
                    case ConsoleKey.RightArrow: if (_pos < _buf.Length) MoveTo(Next(_pos)); continue;
                    case ConsoleKey.Home: MoveTo(LineStart(_pos)); continue;
                    case ConsoleKey.End: MoveTo(LineEnd(_pos)); continue;
                    case ConsoleKey.UpArrow: Up(); continue;
                    case ConsoleKey.DownArrow: Down(); continue;
                }
                if (IsText(k.KeyChar)) Type(k.KeyChar);
            }
        }

        private static bool IsText(char c) => !char.IsControl(c) && !IsPaste(c);
        private static bool IsPaste(char c) => c is >= FirstPaste and < (char)(FirstPaste + MaxPastes);

        /// <summary>
        /// True for the keys whose whole effect is a change of the text at the cursor: a printable character, Backspace, Delete. Keys the
        /// loop handles in another way (Enter, Tab, Esc, cursor and history keys, shortcuts) are not, whatever character they carry.
        /// </summary>
        private static bool EditsTextOnly(ConsoleKeyInfo k) => k.Key switch
        {
            ConsoleKey.Backspace or ConsoleKey.Delete => !k.Modifiers.HasFlag(ConsoleModifiers.Alt),
            ConsoleKey.Enter or ConsoleKey.Tab or ConsoleKey.Escape or ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.UpArrow
                or ConsoleKey.DownArrow or ConsoleKey.Home or ConsoleKey.End => false,
            // Ctrl and Alt together are AltGr on Windows, which types a character
            _ => !char.IsControl(k.KeyChar) && k.Modifiers.HasFlag(ConsoleModifiers.Control) == k.Modifiers.HasFlag(ConsoleModifiers.Alt),
        };

        // ---- keys ----

        private bool Shortcut(ConsoleKey key)
        {
            switch (key)
            {
                case ConsoleKey.A: MoveTo(LineStart(_pos)); return true;
                case ConsoleKey.E: MoveTo(LineEnd(_pos)); return true;
                case ConsoleKey.LeftArrow: MoveTo(WordLeft(_pos)); return true;
                case ConsoleKey.RightArrow: MoveTo(WordRight(_pos)); return true;
                case ConsoleKey.W:
                    var start = _pos;
                    while (start > 0 && char.IsWhiteSpace(_buf[start - 1])) start--;
                    while (start > 0 && !char.IsWhiteSpace(_buf[start - 1])) start--;
                    Remove(start, _pos);
                    return true;
                case ConsoleKey.K:
                    var end = LineEnd(_pos);
                    Remove(_pos, end == _pos ? Next(_pos) : end);
                    return true;
                case ConsoleKey.U:
                    // the whole line, wherever the cursor is; repeated, the line before it
                    var first = LineStart(_pos);
                    var last = LineEnd(_pos);
                    Remove(first == last && first > 0 ? first - 1 : first, last);
                    return true;
                case ConsoleKey.R: StartSearch(); return true;
                default: return false;
            }
        }

        private bool AltShortcut(ConsoleKey key, char c)
        {
            if (key == ConsoleKey.Backspace) { Remove(WordLeft(_pos), _pos); return true; }
            if (key == ConsoleKey.LeftArrow || c is 'b' or 'B') { MoveTo(WordLeft(_pos)); return true; }
            if (key == ConsoleKey.RightArrow || c is 'f' or 'F') { MoveTo(WordRight(_pos)); return true; }
            return false;
        }

        /// <summary>
        /// Esc is a key of its own or the start of what .NET does not (always) translate: Alt+key, ESC[Z (Shift+Tab on some terminals), a marked
        /// paste. In a sequence the next character is there at once. Returns a key read too far.
        /// </summary>
        private ConsoleKeyInfo? Escape()
        {
            var sequence = _keys.KeyAvailable;
            if (!sequence && _items.Count > 0) { _dismissed = _menuKey; Redraw(); }
            var next = _keys.ReadKey(ct);
            if (next.KeyChar != '[')
            {
                if (sequence && next.Key == ConsoleKey.Enter) { Insert("\n"); return null; }
                return sequence && AltShortcut(next.Key, next.KeyChar) ? null : next;
            }
            var arguments = new StringBuilder();
            char last;
            while ((last = _keys.ReadKey(ct).KeyChar) is not '\0' && (last < '@' || last > '~')) arguments.Append(last);
            switch (last, arguments.ToString())
            {
                case ('Z', _): ToggleMode(); break;
                case ('~', "200"): Paste(ReadPaste()); break;
                case ('u', "13;2"): Insert("\n"); break;   // Shift+Enter on terminals set up to tell it from Enter
            }
            return null;
        }

        private void ToggleMode()
        {
            editor.OnToggleMode?.Invoke();
            Redraw(); // the callback may have repainted the status bar and moved the cursor
        }

        private void Up()
        {
            if (_items.Count > 0) { _sel = _sel <= 0 ? _items.Count - 1 : _sel - 1; Redraw(); return; }
            var start = LineStart(_pos);
            if (start > 0) { MoveTo(Snap(LineStart(start - 1), _pos - start)); return; }
            if (_histIndex == 0) return;
            if (_histIndex == _history.Items.Count) _draft = _buf.ToString();
            Recall(_histIndex - 1);
        }

        private void Down()
        {
            if (_items.Count > 0) { _sel = (_sel + 1) % _items.Count; Redraw(); return; }
            var end = LineEnd(_pos);
            if (end < _buf.Length) { MoveTo(Snap(end + 1, _pos - LineStart(_pos))); return; }
            if (_histIndex < _history.Items.Count) Recall(_histIndex + 1);
        }

        private void Recall(int index)
        {
            _histIndex = index;
            _buf.Clear().Append(index == _history.Items.Count ? _draft : Clean(_history.Items[index]));
            _pos = _buf.Length;
            _dismissed = PathWord()?.Text;   // an entry that ends in "@path" must not open the menu, which would take the arrow keys
            Redraw();
        }

        // ---- text ----

        private void Type(char c)
        {
            var end = _pos == _buf.Length;
            _buf.Insert(_pos++, c);
            // Fast path for typing and pasting: a character added at the end, with no menu on screen or about to appear, needs no redraw.
            if (end && !_stale && _menuLines == 0 && InputLayout.IsNarrow(c) && !MayComplete())
            {
                var w = Known(editor._width, 2);
                if (_col + 1 < w) { _col++; _out.Write(c); _out.Flush(); return; }
                if (_row + 1 < MaxRows(0))
                {
                    _out.Write(c + " \r");   // complete the wrap, as in Redraw
                    _out.Flush();
                    _row++;
                    _col = 0;
                    _drawnRows = Math.Max(_drawnRows, _row + 1);
                    return;
                }
            }
            if (char.IsHighSurrogate(c)) _stale = true;   // the other half follows
            else Edited(true);
        }

        private void Insert(string text)
        {
            _buf.Insert(_pos, text);
            _pos += text.Length;
            Edited(true);
        }

        private void Remove(int from, int to)
        {
            _buf.Remove(from, to - from);
            _pos = from;
            Edited(to > from);
        }

        private void Set(string text)
        {
            _buf.Clear().Append(text);
            _pos = _buf.Length;
            Redraw();
        }

        private void MoveTo(int pos) { _pos = pos; Redraw(); }

        // After a key that can only change the text. A paste arrives as a burst of such keys: redrawing the whole entry (and asking the
        // completer) after each of them costs output quadratic in the pasted length, so while another key is already waiting the
        // change is only recorded, and the entry is drawn once, after the last key of the burst or before the first key of another kind.
        private void Edited(bool modified)
        {
            if (modified) _stale = true;
            if (_stale && !_keys.KeyAvailable) Redraw();
        }

        /// <summary>The text with every collapsed paste in full.</summary>
        private string Expanded()
        {
            var sb = new StringBuilder();
            foreach (var c in _buf.ToString())
            {
                if (IsPaste(c)) sb.Append(_pastes[c - FirstPaste]);
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private string? Label(char c)
        {
            if (!IsPaste(c)) return null;
            var text = _pastes[c - FirstPaste];
            var lines = LineCount(text);
            return lines > 1 ? $"[pasted {lines} lines]" : $"[pasted {text.Length} characters]";
        }

        private static int LineCount(string text) => text.AsSpan().TrimEnd('\n').Count('\n') + 1;

        /// <summary>Everything up to the end mark, line breaks and escape sequences included.</summary>
        private string ReadPaste()
        {
            var sb = new StringBuilder();
            while (true)
            {
                var k = _keys.ReadKey(ct);
                if (k.KeyChar != '\0') sb.Append(k.KeyChar);
                else if (k.Key == ConsoleKey.Enter) sb.Append('\n');
                if (k.KeyChar != '~' || sb.Length < PasteEnd.Length || sb.ToString(sb.Length - PasteEnd.Length, PasteEnd.Length) != PasteEnd) continue;
                sb.Length -= PasteEnd.Length;
                return Clean(sb.ToString());
            }
        }

        /// <summary>Text from outside, made safe to show: one kind of line break, no escape sequences or other control characters but the tab.</summary>
        private static string Clean(string text)
        {
            text = StripAnsi(text).Replace("\r\n", "\n").Replace('\r', '\n');
            return text.All(Allowed) ? text : string.Concat(text.Where(Allowed));
            static bool Allowed(char c) => c is '\n' or '\t' || IsText(c);
        }

        private void Paste(string text)
        {
            if ((LineCount(text) > MaxPastedLines || text.Length > MaxPastedLength) && _pastes.Count < MaxPastes)
            {
                _pastes.Add(text);
                text = ((char)(FirstPaste + _pastes.Count - 1)).ToString();
            }
            Insert(text);
        }

        // ---- positions ----

        private int LineStart(int pos)
        {
            while (pos > 0 && _buf[pos - 1] != '\n') pos--;
            return pos;
        }

        private int LineEnd(int pos)
        {
            while (pos < _buf.Length && _buf[pos] != '\n') pos++;
            return pos;
        }

        /// <summary>The position after the character at <paramref name="pos"/>, which may be several chars (surrogates, combining marks).</summary>
        private int Next(int pos)
        {
            if (pos >= _buf.Length) return pos;
            if (_buf[pos] == '\n' || pos + 1 == _buf.Length || (_buf[pos] < 0x300 && _buf[pos + 1] < 0x300)) return pos + 1;
            return pos + StringInfo.GetNextTextElementLength(_buf.ToString(pos, LineEnd(pos) - pos));
        }

        private int Previous(int pos)
        {
            if (pos == 0) return 0;
            // the start of a character is only known from what is before it
            return _buf[pos - 1] < 0x300 ? pos - 1 : Snap(LineStart(pos), pos - 1 - LineStart(pos));
        }

        /// <summary>The last position between two characters that is at most <paramref name="offset"/> into the line starting at <paramref name="start"/>.</summary>
        private int Snap(int start, int offset)
        {
            var end = LineEnd(start);
            var line = _buf.ToString(start, end - start);
            if (offset >= line.Length) return end;
            var at = 0;
            while (at + StringInfo.GetNextTextElementLength(line.AsSpan(at)) is var next && next <= offset) at = next;
            return start + at;
        }

        private int WordLeft(int pos)
        {
            while (pos > 0 && !InWord(_buf[pos - 1])) pos--;
            while (pos > 0 && InWord(_buf[pos - 1])) pos--;
            return pos;
        }

        private int WordRight(int pos)
        {
            while (pos < _buf.Length && !InWord(_buf[pos])) pos++;
            while (pos < _buf.Length && InWord(_buf[pos])) pos++;
            return pos;
        }

        private static bool InWord(char c) => char.IsLetterOrDigit(c) || c == '_' || char.IsSurrogate(c) || char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || IsPaste(c);

        // ---- history search ----

        private void StartSearch()
        {
            _search = new("", _history.Items.Count, 0, _buf.ToString(), _pos);
            Redraw();
        }

        /// <summary>Handles a key of the search; false when the key ended the search and has its usual meaning on the line found.</summary>
        private bool SearchKey(ConsoleKeyInfo k)
        {
            var s = _search!;
            var control = k.Modifiers.HasFlag(ConsoleModifiers.Control) && !k.Modifiers.HasFlag(ConsoleModifiers.Alt);
            if (control && k.Key == ConsoleKey.R) { Find(s.Query, s.Index - 1, keep: true); return true; }
            if (k.Key == ConsoleKey.Backspace && !k.Modifiers.HasFlag(ConsoleModifiers.Alt))
            {
                if (s.Query.Length > 0) Find(s.Query[..^1], _history.Items.Count - 1, keep: false);
                return true;
            }
            if (k.Key == ConsoleKey.Escape && !_keys.KeyAvailable)
            {
                _search = null;
                Restore(s);
                return false;   // read on as after any Esc: a slow terminal may still send the rest of a sequence
            }
            if (EditsTextOnly(k) && k.Key != ConsoleKey.Delete && IsText(k.KeyChar)) { Find(s.Query + k.KeyChar, s.Index, keep: false); return true; }

            _search = null;
            if (s.Index >= 0 && s.Index < _history.Items.Count)
            {
                if (_histIndex == _history.Items.Count) _draft = s.SavedText;
                Recall(s.Index);
                MoveTo(Math.Min(s.Pos, _buf.Length));
            }
            else Restore(s);
            return k.Key == ConsoleKey.Enter;
        }

        private void Restore(Search s) { _buf.Clear().Append(s.SavedText); _pos = s.SavedPos; Redraw(); }

        /// <summary>Looks from entry <paramref name="from"/> towards older ones. <paramref name="keep"/>: without a further match stay on the present one.</summary>
        private void Find(string query, int from, bool keep)
        {
            var s = _search!;
            var shown = s.Index >= 0 && s.Index < _history.Items.Count ? _history.Items[s.Index] : null;
            var found = -1;
            var at = 0;
            if (query.Length > 0)
            {
                for (var i = Math.Min(from, _history.Items.Count - 1); i >= 0 && found < 0; i--)
                {
                    if (keep && _history.Items[i] == shown) continue;   // the same entry again is no older match
                    at = Clean(_history.Items[i]).IndexOf(query, StringComparison.OrdinalIgnoreCase);
                    if (at >= 0) found = i;
                }
                if (found < 0 && keep) return;
            }
            else found = _history.Items.Count;
            _search = s with { Query = query, Index = found, Pos = Math.Max(0, at) };
            _stale = true;
            if (!_keys.KeyAvailable) Redraw();
        }

        // ---- completion ----

        /// <summary>The word before the cursor when it starts with "@" and the cursor is at its end.</summary>
        private (int Start, string Text)? PathWord()
        {
            if (editor.PathCompleter is null || (_pos < _buf.Length && !char.IsWhiteSpace(_buf[_pos]))) return null;
            var start = _pos;
            while (start > 0 && !char.IsWhiteSpace(_buf[start - 1]) && _pos - start < MaxPathWord) start--;
            if (start == _pos || _buf[start] != '@' || (start > 0 && !char.IsWhiteSpace(_buf[start - 1]))) return null;
            var text = _buf.ToString(start, _pos - start);
            return text.Any(IsPaste) ? null : (start, text);
        }

        private bool MayComplete() => (editor.Completer is not null && _buf.Length > 0 && _buf[0] == '/') || PathWord() is not null;

        private void UpdateMenu()
        {
            if (_menuOff || _search is not null) { _items = []; _sel = -1; return; }
            var word = PathWord();
            var command = word is null && editor.Completer is not null && _buf.Length > 0 && _buf[0] == '/';
            var key = word?.Text ?? (command ? _buf.ToString() : null);
            if (key is null) { _menuKey = null; _candidates = []; _dismissed = null; }
            else if (key != _menuKey || _pathMenu == command)
            {
                _menuKey = key;
                _pathMenu = !command;
                _sel = -1;
                if (key != _dismissed) _dismissed = null;
                if (command) _candidates = editor.Completer!(key);
                else if (editor.PathCompleter!(key[1..]) is { } paths)
                {
                    _candidates = paths;
                    // The best match is taken by Enter right away, unless the path is already typed in full: then Enter is Enter.
                    if (paths.Count > 0 && !paths[0].Value.TrimEnd().TrimEnd('/').Equals(key.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) _sel = 0;
                }
                else { _candidates = []; _menuKey = null; }
            }
            _menuStart = word?.Start ?? 0;
            _items = key is null || key == _dismissed || (command && _pos != _buf.Length) ? [] : _candidates;
            if (_sel >= _items.Count) _sel = -1;
        }

        private void Complete()
        {
            if (_items.Count == 0 && _menuKey is null && PathWord() is not null) Redraw();   // the list of files may be there by now
            if (_items.Count == 0) return;
            if (_sel >= 0) Accept(_items[_sel]);
            else if (_pathMenu || _items.Count == 1) Accept(_items[0]);
            else
            {
                var common = CommonPrefix(_items.Select(i => i.Value).ToList());
                if (common.Length > _buf.Length) Set(common);
                else { _sel = 0; Redraw(); }
            }
        }

        private void Accept(CompletionItem item)
        {
            if (!_pathMenu) { Set(item.Value); return; }
            if (_pos < _buf.Length && _buf[_pos] == ' ') _pos++;   // the value brings its own blank
            _buf.Remove(_menuStart, _pos - _menuStart).Insert(_menuStart, item.Value);
            _pos = _menuStart + item.Value.Length;
            Redraw();
        }

        // ---- screen ----

        /// <summary>Leaves the cursor on a new row below the entry (which may span several rows) and takes the menu away.</summary>
        private void Leave()
        {
            _menuOff = true;
            if (_menuLines > 0 || _pos != _buf.Length) { _pos = _buf.Length; Redraw(); }
            _out.Write('\n');
            _out.Flush();
        }

        /// <summary>Rows the entry may take: all but the menu, the status bar and one to spare, since a row that scrolled away cannot be redrawn.</summary>
        private int MaxRows(int menu) => Math.Max(1, Known(editor._height, 1) - 2 - menu);

        // The entry, the menu below it and the cursor position, composed into a single write.
        private void Redraw()
        {
            UpdateMenu();
            var w = Known(editor._width, 2);
            var layout = _search is { } s ? SearchLayout(s, w) : InputLayout.Build(prompt, editor.ContinuationPrompt, _buf.ToString(), _pos, w, Label);
            var menu = Menu(w);
            var visible = Math.Min(layout.Rows.Count, MaxRows(menu.Count));
            _top = Math.Clamp(Math.Clamp(_top, layout.CursorRow - visible + 1, layout.CursorRow), 0, layout.Rows.Count - visible);

            var sb = new StringBuilder();
            if (_row > 0) sb.Append($"\x1b[{_row}A");
            sb.Append('\r');
            // Rows are erased one by one: erasing everything below the cursor would take the status bar with it.
            for (var n = 0; n < visible; n++)
            {
                var row = layout.Rows[_top + n];
                sb.Append(row.Text);
                if (!row.Wraps) sb.Append("\x1b[K");
                if (n + 1 == visible) break;
                // A row filled to its last column leaves the cursor on that column until the next character, which then wraps by itself
                // (so a terminal copies the text as one line). With no character to come, a blank makes it wrap now.
                if (!row.Wraps) sb.Append("\r\n");
                else if (layout.Rows[_top + n + 1].Text.Length == 0) sb.Append(" \r");
            }
            foreach (var line in menu) sb.Append("\r\n").Append(line).Append("\x1b[K");
            var rows = visible + menu.Count;
            for (var n = rows; n < _drawnRows; n++) sb.Append("\r\n\x1b[K");
            var at = Math.Max(rows, _drawnRows) - 1;

            _row = layout.CursorRow - _top;
            _col = layout.CursorCol;
            if (at != _row || _col != layout.EndCol || layout.Rows[_top + visible - 1].Wraps)
            {
                if (at > _row) sb.Append($"\x1b[{at - _row}A");
                sb.Append('\r');
                if (_col > 0) sb.Append($"\x1b[{_col}C");
            }
            _drawnRows = rows;
            _menuLines = menu.Count;
            _stale = false;
            _out.Write(sb.ToString());
            _out.Flush();
        }

        private InputLayout SearchLayout(Search s, int w)
        {
            var found = s.Index >= 0 && s.Index < _history.Items.Count;
            var text = found ? Clean(_history.Items[s.Index]) : "";
            return InputLayout.Build($"({(s.Index < 0 ? "no match" : "search")}) {s.Query}: ", editor.ContinuationPrompt, text, found ? s.Pos : 0, w, Label);
        }

        private List<string> Menu(int w)
        {
            var max = Math.Min(editor.MaxMenuItems, Math.Max(0, Known(editor._height, 1) - 3));
            var start = _sel >= max ? _sel - max + 1 : 0;
            var shown = _items.Skip(start).Take(max).ToList();
            var width = shown.Count == 0 ? 0 : shown.Max(i => Band.Cells(i.Value.TrimEnd()));
            return shown.Select((item, n) =>
            {
                var line = Band.Fit($"  {Band.Pad(item.Value.TrimEnd(), width)}  {item.Hint}", w - 1, "");   // a wrapped menu line would break the way back up
                return start + n == _sel ? $"\x1b[7m{line}\x1b[0m" : $"\x1b[2m{line}\x1b[0m";
            }).ToList();
        }
    }

    private static string CommonPrefix(IReadOnlyList<string> items)
    {
        var p = items[0];
        foreach (var i in items)
        {
            var n = 0;
            while (n < p.Length && n < i.Length && char.ToLowerInvariant(p[n]) == char.ToLowerInvariant(i[n])) n++;
            p = p[..n];
        }
        return p;
    }
}
