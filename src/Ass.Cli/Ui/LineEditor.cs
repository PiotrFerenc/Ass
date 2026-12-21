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

public sealed class InputHistory
{
    private readonly List<string> _items = [];
    private readonly int _max;

    public InputHistory(int max = 500) => _max = max;

    public IReadOnlyList<string> Items => _items;

    public void Add(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return;
        if (_items.Count > 0 && _items[^1] == entry) return;
        _items.Add(entry);
        if (_items.Count > _max) _items.RemoveAt(0);
    }

    public void Load(string path)
    {
        if (!File.Exists(path)) return;
        foreach (var l in File.ReadAllLines(path)) Add(l.Replace("\\n", "\n"));
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllLines(path, _items.Select(i => i.Replace("\n", "\\n")));
    }
}

/// <summary>One Tab-completion candidate: the full replacement line plus a short description shown in the menu.</summary>
public sealed record CompletionItem(string Value, string Hint = "");

/// <summary>
/// Minimal line editor: cursor movement, history (up/down), multi-line via trailing backslash or Shift+Enter.
/// A character typed at the end of the line is written on its own; every other change redraws the line with one write, and when more
/// keys are already waiting (a paste) the text changes are all applied first and drawn once. With a known
/// terminal width the editor follows the line over as many rows as it wraps to (one cell per character is assumed, so double-width
/// characters are only placed right while the line fits in one row).
/// </summary>
public sealed class LineEditor
{
    private readonly IKeySource _keys;
    private readonly TextWriter _out;
    private readonly Func<int>? _width;

    /// <param name="width">Current terminal width in columns; null or a value below 2 means unknown (the line is treated as one row).</param>
    public LineEditor(IKeySource keys, TextWriter output, InputHistory? history = null, Func<int>? width = null)
    {
        _keys = keys;
        _out = output;
        _width = width;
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

    /// <summary>Most candidates shown at once in the menu below the line.</summary>
    public int MaxMenuItems { get; set; } = 8;

    /// <summary>
    /// Reads one (possibly multi-line) entry. Returns null on Ctrl+D at an empty line (EOF). Throws
    /// <see cref="OperationCanceledException"/> when the token is cancelled while waiting for a key.
    /// </summary>
    public string? ReadLine(string prompt, CancellationToken ct = default)
    {
        var result = new StringBuilder();
        var currentPrompt = prompt;
        while (true)
        {
            var (text, newline) = ReadSingle(currentPrompt, ct);
            if (text is null) return result.Length == 0 ? null : result.ToString();
            if (newline)
            {
                result.Append(text).Append('\n');
                currentPrompt = ContinuationPrompt;
                continue;
            }
            if (text.EndsWith('\\'))
            {
                result.Append(text[..^1]).Append('\n');
                currentPrompt = ContinuationPrompt;
                continue;
            }
            result.Append(text);
            var final = result.ToString();
            History.Add(final);
            return final;
        }
    }

    private int Width()
    {
        var w = _width?.Invoke() ?? 0;
        return w > 1 ? w : int.MaxValue;
    }

    /// <summary>Number of terminal cells the prompt takes: its characters without ANSI control sequences.</summary>
    internal static int VisibleLength(string text)
    {
        var n = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\x1b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                i += 2;
                while (i < text.Length && (text[i] < '@' || text[i] > '~')) i++;
                continue;
            }
            n++;
        }
        return n;
    }

    private (string? Text, bool Newline) ReadSingle(string prompt, CancellationToken ct)
    {
        var buf = new StringBuilder();
        var pos = 0;
        var histIndex = History.Items.Count;
        var draft = "";
        var promptCells = VisibleLength(prompt);
        var drawn = 0;          // characters of the buffer that are on screen
        var row = 0;            // terminal row of the cursor, counted from the row the prompt starts on
        var changed = false;    // the text changed since the completer was last asked
        IReadOnlyList<CompletionItem> candidates = [];
        IReadOnlyList<CompletionItem> items = [];
        var sel = -1;
        var menuLines = 0;
        var menuOff = false;
        var stale = false;      // the text changed but was not drawn: more keys were waiting (see Edited)
        _out.Write(prompt);
        _out.Flush();

        bool MayComplete() => !menuOff && Completer is not null && buf.Length > 0 && buf[0] == '/';

        // The line, the menu below it and the cursor position, composed into a single write.
        void Redraw()
        {
            var w = Width();
            var sb = new StringBuilder();
            if (row > 0) sb.Append($"\x1b[{row}A");
            var pad = Math.Max(0, drawn - buf.Length);
            sb.Append('\r').Append(prompt).Append(buf).Append(' ', pad);
            var end = promptCells + buf.Length + pad;
            // A row filled to its last column leaves the cursor on that column until the next character; one more space makes the
            // terminal wrap now, so the cursor really is where the row arithmetic says.
            if (end > 0 && end % w == 0) sb.Append(" \r");
            var endRow = end / w;
            DrawMenu(sb, w);
            var cur = promptCells + pos;
            if (pad > 0 || pos < buf.Length || menuLines > 0)
            {
                // the cursor is not where it belongs: go back to the prompt and write up to the cursor again
                if (endRow > 0) sb.Append($"\x1b[{endRow}A");
                sb.Append('\r').Append(prompt).Append(buf, 0, pos);
                if (cur > 0 && cur % w == 0) sb.Append("\r\x1b[1B");
            }
            row = cur / w;
            drawn = buf.Length;
            stale = false;
            _out.Write(sb.ToString());
            _out.Flush();
        }

        void DrawMenu(StringBuilder sb, int w)
        {
            if (changed)
            {
                changed = false;
                sel = -1;
                candidates = Completer is not null && buf.Length > 0 && buf[0] == '/' ? Completer(buf.ToString()) : [];
            }
            items = !menuOff && pos == buf.Length ? candidates : [];
            if (sel >= items.Count) sel = -1;
            if (menuLines > 0 || items.Count > 0) sb.Append("\x1b[J");
            var start = sel >= MaxMenuItems ? sel - MaxMenuItems + 1 : 0;
            var shown = items.Skip(start).Take(MaxMenuItems).ToList();
            var width = shown.Count == 0 ? 0 : shown.Max(i => i.Value.TrimEnd().Length);
            for (var n = 0; n < shown.Count; n++)
            {
                var line = $"  {shown[n].Value.TrimEnd().PadRight(width)}  {shown[n].Hint}";
                if (line.Length >= w) line = line[..(w - 1)];   // a wrapped menu line would break the way back up
                sb.Append("\n\r");
                sb.Append(start + n == sel ? $"\x1b[7m{line}\x1b[0m" : $"\x1b[2m{line}\x1b[0m");
            }
            if (shown.Count > 0) sb.Append($"\x1b[{shown.Count}A");
            menuLines = shown.Count;
        }

        ConsoleKeyInfo? replay = null;
        while (true)
        {
            var k = replay ?? _keys.ReadKey(ct);
            replay = null;
            // Everything but a plain text change looks at what is on screen (the menu, the selection) or leaves the line, so the text
            // collected from a paste is drawn before such a key is handled.
            if (stale && !EditsTextOnly(k)) Redraw();
            if (k.Key == ConsoleKey.Tab && !k.Modifiers.HasFlag(ConsoleModifiers.Shift) && items.Count > 0)
            {
                if (sel >= 0) Set(items[sel].Value);
                else if (items.Count == 1) Set(items[0].Value);
                else
                {
                    var common = CommonPrefix(items.Select(i => i.Value).ToList());
                    if (common.Length > buf.Length) Set(common);
                    else { sel = 0; Redraw(); }
                }
                continue;
            }
            if (k.Key == ConsoleKey.Tab && k.Modifiers.HasFlag(ConsoleModifiers.Shift)) { ToggleMode(); continue; }
            if (k.Key == ConsoleKey.Escape)
            {
                // Some terminals deliver Shift+Tab as the raw back-tab sequence ESC [ Z.
                var next = _keys.ReadKey(ct);
                if (next.KeyChar != '[') { replay = next; continue; }
                char last;
                do last = _keys.ReadKey(ct).KeyChar; while (last is not '\0' && (last < '@' || last > '~'));
                if (last == 'Z') ToggleMode();
                continue;
            }
            switch (k.Key)
            {
                case ConsoleKey.Enter when sel >= 0 && items.Count > 0:
                    Set(items[sel].Value);
                    continue;
                case ConsoleKey.Enter:
                    // leave the cursor after the last character (the line may span several rows) and take the menu away
                    if (menuLines > 0 || pos != buf.Length) { menuOff = true; pos = buf.Length; Redraw(); }
                    _out.Write('\n');
                    _out.Flush();
                    return (buf.ToString(), k.Modifiers.HasFlag(ConsoleModifiers.Shift));
                case ConsoleKey.Backspace:
                    if (pos > 0) { buf.Remove(--pos, 1); Edited(true); }
                    else Edited(false);
                    continue;
                case ConsoleKey.Delete:
                    if (pos < buf.Length) { buf.Remove(pos, 1); Edited(true); }
                    else Edited(false);
                    continue;
                case ConsoleKey.LeftArrow: if (pos > 0) { pos--; Redraw(); } continue;
                case ConsoleKey.RightArrow: if (pos < buf.Length) { pos++; Redraw(); } continue;
                case ConsoleKey.Home: pos = 0; Redraw(); continue;
                case ConsoleKey.End: pos = buf.Length; Redraw(); continue;
                case ConsoleKey.UpArrow when items.Count > 0:
                    sel = sel <= 0 ? items.Count - 1 : sel - 1; Redraw(); continue;
                case ConsoleKey.DownArrow when items.Count > 0:
                    sel = (sel + 1) % items.Count; Redraw(); continue;
                case ConsoleKey.UpArrow:
                    if (histIndex > 0)
                    {
                        if (histIndex == History.Items.Count) draft = buf.ToString();
                        histIndex--;
                        Set(History.Items[histIndex]);
                    }
                    continue;
                case ConsoleKey.DownArrow:
                    if (histIndex < History.Items.Count)
                    {
                        histIndex++;
                        Set(histIndex == History.Items.Count ? draft : History.Items[histIndex]);
                    }
                    continue;
                case ConsoleKey.D when k.Modifiers.HasFlag(ConsoleModifiers.Control):
                    if (buf.Length == 0) { _out.Write('\n'); return (null, false); }
                    continue;
                case ConsoleKey.U when k.Modifiers.HasFlag(ConsoleModifiers.Control):
                    buf.Clear(); pos = 0; changed = true; Redraw(); continue;
            }
            if (!char.IsControl(k.KeyChar))
            {
                buf.Insert(pos++, k.KeyChar);
                if (!stale && pos == buf.Length && menuLines == 0 && !MayComplete()) { changed = true; AppendTyped(k.KeyChar); }
                else Edited(true);
            }
        }

        // After a key that can only change the text. A paste arrives as a burst of such keys: redrawing the whole line (and asking the
        // completer) after each of them costs output quadratic in the pasted length, so while another key is already waiting the
        // change is only recorded, and the line is drawn once, after the last key of the burst or before the first key of another kind.
        void Edited(bool modified)
        {
            if (modified) { changed = true; stale = true; }
            if (stale && !_keys.KeyAvailable) Redraw();
        }

        // Fast path for typing and pasting: a character added at the end, with no menu on screen or about to appear, needs no redraw.
        void AppendTyped(char c)
        {
            var end = promptCells + buf.Length;
            var w = Width();
            if (end % w == 0) _out.Write(c + " \r");   // complete the wrap, as in Redraw
            else _out.Write(c);
            _out.Flush();
            row = end / w;
            drawn = buf.Length;
        }

        void ToggleMode()
        {
            OnToggleMode?.Invoke();
            Redraw(); // the callback may have repainted the status bar and moved the cursor
        }

        void Set(string s)
        {
            buf.Clear();
            buf.Append(s.Replace("\n", " "));
            pos = buf.Length;
            changed = true;
            Redraw();
        }
    }

    /// <summary>
    /// True for the keys whose whole effect is a change of the text at the cursor: a printable character, Backspace, Delete. Keys the
    /// loop handles in another way (Enter, Tab, Esc, cursor and history keys, Ctrl+D, Ctrl+U) are not, whatever character they carry.
    /// </summary>
    private static bool EditsTextOnly(ConsoleKeyInfo k) => k.Key switch
    {
        ConsoleKey.Backspace or ConsoleKey.Delete => true,
        ConsoleKey.Enter or ConsoleKey.Tab or ConsoleKey.Escape or ConsoleKey.LeftArrow or ConsoleKey.RightArrow or ConsoleKey.UpArrow
            or ConsoleKey.DownArrow or ConsoleKey.Home or ConsoleKey.End => false,
        ConsoleKey.D or ConsoleKey.U when k.Modifiers.HasFlag(ConsoleModifiers.Control) => false,
        _ => !char.IsControl(k.KeyChar),
    };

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
