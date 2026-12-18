using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Ass.Cli.Ui;

/// <summary>Linear (non full-screen) renderer for streamed model text, tool status lines, todos and mode.</summary>
public sealed partial class StreamingRenderer
{
    private static readonly HashSet<string> Keywords = new(StringComparer.Ordinal)
    {
        "public","private","protected","internal","static","class","record","struct","interface","enum","namespace","using",
        "return","if","else","for","foreach","while","switch","case","new","var","void","int","string","bool","async","await",
        "def","function","const","let","import","from","true","false","null","this","throw","try","catch","finally","readonly","override","abstract","sealed"
    };

    private readonly IAnsiConsole _console;
    private readonly Theme _theme;
    private readonly StringBuilder _line = new();
    private int _emitted;
    private bool _inFence;
    private bool _fenceLine;
    private bool _decided;
    private bool _prefixDone;
    private bool _bold, _italic, _code;
    private Style? _base;

    public StreamingRenderer(IAnsiConsole console, Theme theme)
    {
        _console = console;
        _theme = theme;
    }

    public bool InCodeBlock => _inFence;

    /// <summary>Appends a streamed text delta. Prose is written immediately; code is highlighted line by line.</summary>
    public void Append(string delta)
    {
        foreach (var c in delta)
        {
            if (c == '\r') continue;
            if (c == '\n') { EndLine(); continue; }
            _line.Append(c);
            if (!_decided) Decide();
            if (_decided && !_fenceLine && !_inFence) Flush();
        }
    }

    /// <summary>Flushes any partial line and ends the message.</summary>
    public void Complete()
    {
        if (_line.Length > 0 || _emitted > 0) EndLine();
        _inFence = false;
    }

    private void Decide()
    {
        var t = _line.ToString().TrimStart();
        if (t.Length == 0) return;
        if (t.StartsWith("```", StringComparison.Ordinal)) { _decided = true; _fenceLine = true; return; }
        if ("```".StartsWith(t, StringComparison.Ordinal)) return; // still ambiguous: hold back
        if (t is "-" or "*" || (t.Length <= 6 && t.All(ch => ch == '#'))) return; // bullet / heading marker: wait for next char
        _decided = true;
    }

    private void Flush(bool final = false)
    {
        var text = _line.ToString();
        var i = _emitted;
        if (!_prefixDone)
        {
            _prefixDone = true;
            var n = text.Length - text.TrimStart().Length;
            var rest = text[n..];
            if (rest.Length >= 2 && (rest[0] is '-' or '*') && rest[1] == ' ')
            {
                _console.Write(new Text(new string(' ', n) + (_theme.Unicode ? "•" : "-") + " ", _theme.Accent));
                i = n + 2;
            }
            else if (rest.StartsWith('#'))
            {
                var h = 0;
                while (h < rest.Length && rest[h] == '#') h++;
                _base = _theme.Heading;
                if (h <= 6 && h < rest.Length && rest[h] == ' ') i = n + h + 1;
            }
            else if (rest.StartsWith("> ", StringComparison.Ordinal))
            {
                _base = _theme.Dim;
            }
        }
        var buf = new StringBuilder();
        void Emit()
        {
            if (buf.Length == 0) return;
            _console.Write(new Text(buf.ToString(), CurrentStyle()));
            buf.Clear();
        }
        while (i < text.Length)
        {
            var ch = text[i];
            if (ch == '`') { Emit(); _code = !_code; i++; continue; }
            if (ch == '*' && !_code)
            {
                if (i + 1 >= text.Length && !final) break; // could be the start of "**"
                if (i + 1 < text.Length && text[i + 1] == '*') { Emit(); _bold = !_bold; i += 2; continue; }
                var next = i + 1 < text.Length ? text[i + 1] : ' ';
                if (_italic || !char.IsWhiteSpace(next)) { Emit(); _italic = !_italic; i++; continue; }
            }
            buf.Append(ch);
            i++;
        }
        Emit();
        _emitted = i;
    }

    private Style CurrentStyle()
    {
        var style = _code ? _theme.Accent : _base ?? _theme.Plain;
        var deco = (_bold ? Decoration.Bold : Decoration.None) | (_italic ? Decoration.Italic : Decoration.None);
        return deco == Decoration.None ? style : style.Combine(new Style(decoration: deco));
    }

    private void EndLine()
    {
        var text = _line.ToString();
        if (!_decided && text.Length > 0) _decided = true;
        if (_fenceLine)
        {
            _console.Write(new Text(text, _theme.Dim));
            _inFence = !_inFence;
        }
        else if (_inFence)
        {
            WriteHighlighted(text);
        }
        else
        {
            Flush(final: true);
        }
        _console.WriteLine();
        _line.Clear();
        _emitted = 0;
        _prefixDone = false;
        _bold = _italic = _code = false;
        _base = null;
        _decided = false;
        _fenceLine = false;
    }

    private void WriteHighlighted(string code)
    {
        var pos = 0;
        foreach (Match m in TokenRegex().Matches(code))
        {
            if (m.Index > pos) _console.Write(new Text(code[pos..m.Index], _theme.Code));
            var style = m.Groups["c"].Success ? _theme.Comment
                : m.Groups["s"].Success ? _theme.StringLiteral
                : m.Groups["n"].Success ? _theme.Number
                : Keywords.Contains(m.Value) ? _theme.Keyword : _theme.Code;
            _console.Write(new Text(m.Value, style));
            pos = m.Index + m.Length;
        }
        if (pos < code.Length) _console.Write(new Text(code[pos..], _theme.Code));
    }

    [GeneratedRegex("""(?<c>//.*$|#.*$)|(?<s>"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')|(?<n>\b\d+(?:\.\d+)?\b)|(?<w>\b[A-Za-z_][A-Za-z0-9_]*\b)""")]
    private static partial Regex TokenRegex();

    // ---- tool status ----

    public void RenderToolCall(ToolCallStatus s)
    {
        var args = string.IsNullOrWhiteSpace(s.ArgumentsSummary) ? "" : $"({Truncate(s.ArgumentsSummary!, 80)})";
        var dur = s.Duration is { } d ? $" {FormatDuration(d)}" : "";
        switch (s.State)
        {
            case ToolCallState.Started:
                _console.Write(new Text($"{_theme.Bullet} {s.ToolName}{args} {_theme.Ellipsis}", _theme.Dim));
                break;
            case ToolCallState.Completed:
                _console.Write(new Text($"{_theme.Check} ", _theme.Success));
                _console.Write(new Text($"{s.ToolName}{args} completed{dur}", _theme.Dim));
                break;
            default:
                _console.Write(new Text($"{_theme.Cross} {s.ToolName}{args} failed", _theme.Error));
                if (!string.IsNullOrWhiteSpace(s.Error)) _console.Write(new Text($": {Truncate(s.Error!, 160)}", _theme.Error));
                _console.Write(new Text(dur, _theme.Dim));
                break;
        }
        _console.WriteLine();
    }

    /// <summary>Redraws a running tool as a single in-place line (no newline) with a spinner frame; <c>frame</c> null = static bullet.</summary>
    public void RenderToolRunning(ToolCallStatus s, int? frame)
    {
        var frames = _theme.Unicode ? "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏" : "|/-\\";
        var glyph = frame is { } f ? frames[f % frames.Length].ToString() : _theme.Bullet;
        var args = string.IsNullOrWhiteSpace(s.ArgumentsSummary) ? "" : $"({Truncate(s.ArgumentsSummary!, 80)})";
        var body = Truncate($" {s.ToolName}{args} {_theme.Ellipsis}", Math.Max(10, _console.Profile.Width - 3));
        _console.Profile.Out.Writer.Write("\r\u001b[2K");
        _console.Write(new Text(glyph, _theme.Accent));
        _console.Write(new Text(body, _theme.Dim));
    }

    /// <summary>Redraws the in-place "waiting for the model" line: spinner frame, label and, from one second on, the elapsed time.</summary>
    public void RenderThinking(int frame, TimeSpan elapsed)
    {
        var frames = _theme.Unicode ? "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏" : "|/-\\";
        var time = elapsed.TotalSeconds >= 1 ? $" {FormatDuration(TimeSpan.FromSeconds(Math.Floor(elapsed.TotalSeconds)))}" : "";
        var body = Truncate($" Thinking{_theme.Ellipsis}{time}", Math.Max(10, _console.Profile.Width - 3));
        _console.Profile.Out.Writer.Write("\r\u001b[2K");
        _console.Write(new Text(frames[frame % frames.Length].ToString(), _theme.Accent));
        _console.Write(new Text(body, _theme.Dim));
    }

    /// <summary>Removes the in-place tool line so the final status can take its place.</summary>
    public void ClearLine() => _console.Profile.Out.Writer.Write("\r\u001b[2K");

    // ---- mode / todos ----

    public static string ModeBadge(AgentMode mode) => mode == AgentMode.Plan ? "[PLAN]" : "[EXECUTE]";

    public void RenderMode(AgentMode mode)
    {
        _console.Write(new Text($"Mode: {ModeBadge(mode)}", mode == AgentMode.Plan ? _theme.Warning : _theme.Success));
        _console.WriteLine();
    }

    public void RenderTodos(IReadOnlyList<TodoItem> todos)
    {
        if (todos.Count == 0)
        {
            _console.Write(new Text("No todos.", _theme.Dim));
            _console.WriteLine();
            return;
        }
        var rows = todos.Select<TodoItem, IRenderable>(t => t.Status switch
        {
            TodoStatus.Done => new Text($"[x] {t.Text}", _theme.Dim),
            TodoStatus.InProgress => new Text($"[~] {t.Text}", _theme.Accent),
            _ => new Text($"[ ] {t.Text}", _theme.Plain),
        });
        var done = todos.Count(t => t.Status == TodoStatus.Done);
        _console.Write(new Text($"Todos {done}/{todos.Count}", _theme.Dim));
        _console.WriteLine();
        foreach (var row in rows) { _console.Write(new Padder(row, new Padding(2, 0, 0, 0))); }
    }

    public static string FormatDuration(TimeSpan d) =>
        d.TotalSeconds < 1 ? $"{d.TotalMilliseconds:0}ms" : d.TotalMinutes < 1 ? $"{d.TotalSeconds:0.0}s" : $"{(int)d.TotalMinutes}m{d.Seconds:00}s";

    internal static string Truncate(string s, int max)
    {
        s = s.ReplaceLineEndings(" ");
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
