using System.Text;

namespace Ass.Cli.Ui;

/// <summary>Abstraction over key input so the editor can be tested.</summary>
public interface IKeySource
{
    ConsoleKeyInfo ReadKey();
}

public sealed class ConsoleKeySource : IKeySource
{
    public ConsoleKeyInfo ReadKey() => Console.ReadKey(intercept: true);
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

/// <summary>Minimal line editor: cursor movement, history (up/down), multi-line via trailing backslash or Shift+Enter.</summary>
public sealed class LineEditor
{
    private readonly IKeySource _keys;
    private readonly TextWriter _out;

    public LineEditor(IKeySource keys, TextWriter output, InputHistory? history = null)
    {
        _keys = keys;
        _out = output;
        History = history ?? new InputHistory();
    }

    public InputHistory History { get; }
    public string ContinuationPrompt { get; set; } = "... ";

    /// <summary>Invoked on Shift+Tab (also the raw ESC [ Z sequence). The typed text is left untouched.</summary>
    public Action? OnToggleMode { get; set; }

    /// <summary>Tab completion: given the current text, returns the full candidate lines (empty when nothing applies).</summary>
    public Func<string, IReadOnlyList<string>>? Completer { get; set; }

    /// <summary>Reads one (possibly multi-line) entry. Returns null on Ctrl+D at an empty line (EOF).</summary>
    public string? ReadLine(string prompt)
    {
        var result = new StringBuilder();
        var currentPrompt = prompt;
        while (true)
        {
            var (text, newline) = ReadSingle(currentPrompt);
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

    private (string? Text, bool Newline) ReadSingle(string prompt)
    {
        var buf = new StringBuilder();
        var pos = 0;
        var histIndex = History.Items.Count;
        var draft = "";
        var drawn = 0;
        _out.Write(prompt);
        _out.Flush();

        void Redraw()
        {
            var pad = Math.Max(0, drawn - buf.Length);
            _out.Write('\r');
            _out.Write(prompt);
            _out.Write(buf.ToString());
            _out.Write(new string(' ', pad));
            _out.Write('\r');
            _out.Write(prompt);
            _out.Write(buf.ToString(0, pos));
            _out.Flush();
            drawn = buf.Length;
        }

        ConsoleKeyInfo? replay = null;
        IReadOnlyList<string>? cycle = null;
        var cycleIdx = 0;
        while (true)
        {
            var k = replay ?? _keys.ReadKey();
            replay = null;
            if (k.Key == ConsoleKey.Tab && !k.Modifiers.HasFlag(ConsoleModifiers.Shift) && Completer is not null)
            {
                if (cycle is null)
                {
                    var text = buf.ToString();
                    var matches = pos == buf.Length ? Completer(text) : [];
                    if (matches.Count == 1) Set(matches[0]);
                    else if (matches.Count > 1)
                    {
                        var common = CommonPrefix(matches);
                        if (common.Length > text.Length) Set(common);
                        else { cycle = matches; cycleIdx = 0; Set(cycle[0]); }
                    }
                }
                else
                {
                    cycleIdx = (cycleIdx + 1) % cycle.Count;
                    Set(cycle[cycleIdx]);
                }
                continue;
            }
            cycle = null;
            if (k.Key == ConsoleKey.Tab && k.Modifiers.HasFlag(ConsoleModifiers.Shift)) { ToggleMode(); continue; }
            if (k.Key == ConsoleKey.Escape)
            {
                // Some terminals deliver Shift+Tab as the raw back-tab sequence ESC [ Z.
                var next = _keys.ReadKey();
                if (next.KeyChar != '[') { replay = next; continue; }
                char last;
                do last = _keys.ReadKey().KeyChar; while (last is not '\0' && (last < '@' || last > '~'));
                if (last == 'Z') ToggleMode();
                continue;
            }
            switch (k.Key)
            {
                case ConsoleKey.Enter:
                    _out.Write('\n');
                    _out.Flush();
                    return (buf.ToString(), k.Modifiers.HasFlag(ConsoleModifiers.Shift));
                case ConsoleKey.Backspace:
                    if (pos > 0) { buf.Remove(--pos, 1); Redraw(); }
                    continue;
                case ConsoleKey.Delete:
                    if (pos < buf.Length) { buf.Remove(pos, 1); Redraw(); }
                    continue;
                case ConsoleKey.LeftArrow: if (pos > 0) { pos--; Redraw(); } continue;
                case ConsoleKey.RightArrow: if (pos < buf.Length) { pos++; Redraw(); } continue;
                case ConsoleKey.Home: pos = 0; Redraw(); continue;
                case ConsoleKey.End: pos = buf.Length; Redraw(); continue;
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
                    buf.Clear(); pos = 0; Redraw(); continue;
            }
            if (!char.IsControl(k.KeyChar))
            {
                buf.Insert(pos++, k.KeyChar);
                Redraw();
            }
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
            Redraw();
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
