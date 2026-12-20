using System.Text;
using System.Text.RegularExpressions;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Ass.Cli.Ui;

/// <summary>Linear (non full-screen) renderer for streamed model text, tool status lines, todos and mode.</summary>
public sealed partial class StreamingRenderer
{
    private static readonly HashSet<string> CLikeKeywords = new(StringComparer.Ordinal)
    {
        "public","private","protected","internal","static","class","record","struct","interface","enum","namespace","using",
        "return","if","else","for","foreach","while","do","switch","case","break","continue","default","new","var","void","int","long",
        "double","float","char","byte","string","bool","boolean","async","await","function","const","let","import","from","export",
        "extends","implements","package","type","typeof","true","false","null","undefined","this","throw","try","catch","finally",
        "readonly","override","abstract","sealed","virtual","final","func","defer","fn","mut","impl","pub","match","use"
    };

    private static readonly HashSet<string> PythonKeywords = new(StringComparer.Ordinal)
    {
        "def","class","return","if","elif","else","for","while","in","not","and","or","is","import","from","as","with","try",
        "except","finally","raise","lambda","yield","pass","break","continue","None","True","False","async","await","self",
        "global","nonlocal","assert","del"
    };

    private static readonly HashSet<string> GenericKeywords = new(CLikeKeywords.Concat(PythonKeywords), StringComparer.Ordinal);

    private static readonly HashSet<string> JsonKeywords = new(StringComparer.Ordinal) { "true", "false", "null" };

    private enum Lang { Plain, Diff, CLike, Python, Generic, Hash, Json, Unknown }

    private static readonly Dictionary<string, Lang> LangMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["diff"] = Lang.Diff, ["patch"] = Lang.Diff,
        ["csharp"] = Lang.CLike, ["cs"] = Lang.CLike, ["c#"] = Lang.CLike, ["java"] = Lang.CLike, ["javascript"] = Lang.CLike,
        ["js"] = Lang.CLike, ["jsx"] = Lang.CLike, ["typescript"] = Lang.CLike, ["ts"] = Lang.CLike, ["tsx"] = Lang.CLike,
        ["kotlin"] = Lang.CLike, ["scala"] = Lang.CLike, ["c"] = Lang.CLike, ["cpp"] = Lang.CLike, ["c++"] = Lang.CLike,
        ["go"] = Lang.CLike, ["golang"] = Lang.CLike, ["rust"] = Lang.CLike, ["rs"] = Lang.CLike, ["swift"] = Lang.CLike,
        ["dart"] = Lang.CLike, ["php"] = Lang.CLike,
        ["python"] = Lang.Python, ["py"] = Lang.Python,
        ["json"] = Lang.Json, ["jsonc"] = Lang.Json,
        ["yaml"] = Lang.Hash, ["yml"] = Lang.Hash, ["toml"] = Lang.Hash, ["ini"] = Lang.Hash, ["bash"] = Lang.Hash,
        ["sh"] = Lang.Hash, ["shell"] = Lang.Hash, ["zsh"] = Lang.Hash, ["fish"] = Lang.Hash, ["dockerfile"] = Lang.Hash,
        ["text"] = Lang.Plain, ["txt"] = Lang.Plain, ["plaintext"] = Lang.Plain, ["markdown"] = Lang.Plain, ["md"] = Lang.Plain,
        ["console"] = Lang.Plain, ["log"] = Lang.Plain, ["csv"] = Lang.Plain, ["xml"] = Lang.Plain, ["html"] = Lang.Plain,
        ["output"] = Lang.Plain, ["powershell"] = Lang.Hash, ["ps1"] = Lang.Hash,
    };

    private const string StrPart = """(?<s>"(?:\.|[^"\\])*"|'(?:\.|[^'\\])*')""";
    private const string NumPart = """(?<n>\b(?:0[xX][0-9A-Fa-f]+|0[bB][01]+|\d+(?:\.\d+)?)\b)""";
    private const string WordPart = """(?<w>\b[A-Za-z_][A-Za-z0-9_]*\b)""";

    private static Regex Build(string? comment, bool nums, bool words)
    {
        var parts = new List<string>();
        if (comment is not null) parts.Add($"(?<c>{comment})");
        parts.Add(StrPart);
        if (nums) parts.Add(NumPart);
        if (words) parts.Add(WordPart);
        return new Regex(string.Join('|', parts), RegexOptions.CultureInvariant);
    }

    private static readonly Regex CLikeRx = Build("//.*$", true, true);
    private static readonly Regex PythonRx = Build("#.*$", true, true);
    private static readonly Regex GenericRx = Build("//.*$|#.*$", true, true);
    private static readonly Regex HashRx = Build("#.*$", false, false);
    private static readonly Regex JsonRx = Build(null, true, true);
    private static readonly Regex NumberOnlyRx = new(NumPart, RegexOptions.CultureInvariant);
    private static readonly Regex LinkRx = new("""\G\[(?<t>[^\]\n]*)\]\((?<u>[^)\s]*)\)""", RegexOptions.CultureInvariant);
    private static readonly Regex LinkPartialRx = new("""\G\[[^\]\n]*(?:\](?:\([^)\s]*)?)?$""", RegexOptions.CultureInvariant);
    private static readonly Regex InlineLinkRx = new("""\[([^\]\n]*)\]\(([^)\s]*)\)""", RegexOptions.CultureInvariant);
    private static readonly Regex NumberedRx = new("""^(\d{1,3})([.)]) """, RegexOptions.CultureInvariant);
    private static readonly Regex NumberHoldRx = new("""^\d{1,3}[.)]?$""", RegexOptions.CultureInvariant);
    private static readonly Regex HRuleRx = new("""^(?:-{3,}|\*{3,}|_{3,})$""", RegexOptions.CultureInvariant);
    private static readonly Regex TableSepRx = new("""^:?-+:?$""", RegexOptions.CultureInvariant);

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
    private bool _tableLine;
    private readonly List<string> _table = [];
    private Lang _lang = Lang.Unknown;
    private bool _langEmpty;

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
            if (_table.Count > 0 && _line.Length == 0 && !char.IsWhiteSpace(c) && c != '|') FlushTable();
            _line.Append(c);
            if (!_decided) Decide();
            if (_decided && !_fenceLine && !_inFence && !_tableLine) Flush();
        }
    }

    /// <summary>Flushes any partial line and ends the message.</summary>
    public void Complete()
    {
        if (_line.Length > 0 || _emitted > 0) EndLine();
        FlushTable();
        _inFence = false;
    }

    private void Decide()
    {
        var t = _line.ToString().TrimStart();
        if (t.Length == 0) return;
        if (t.StartsWith("```", StringComparison.Ordinal)) { _decided = true; _fenceLine = true; return; }
        if (!_inFence && t[0] == '|') { _decided = true; _tableLine = true; return; }
        if ("```".StartsWith(t, StringComparison.Ordinal)) return; // still ambiguous: hold back
        if (t.Length <= 6 && t.All(ch => ch == '#')) return; // heading marker: wait for next char
        if (t.All(ch => ch == t[0]) && t[0] is '-' or '*' or '_' && t.Length < 80) return; // bullet / emphasis / horizontal rule: wait
        if (NumberHoldRx.IsMatch(t)) return; // possible numbered list marker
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
            else if (NumberedRx.Match(rest) is { Success: true } nm)
            {
                _console.Write(new Text(new string(' ', n) + nm.Groups[1].Value + nm.Groups[2].Value + " ", _theme.Dim));
                i = n + nm.Length;
            }
            else if (rest.StartsWith('#'))
            {
                var h = 0;
                while (h < rest.Length && rest[h] == '#') h++;
                var bold = new Style(decoration: Decoration.Bold);
                _base = h switch
                {
                    1 => _theme.Accent.Combine(bold),
                    2 => _theme.Heading.Combine(bold),
                    _ => _theme.Dim.Combine(bold),
                };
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
            if (ch == '[' && !_code)
            {
                if (LinkRx.Match(text, i) is { Success: true } lm)
                {
                    Emit();
                    _console.Write(new Text(lm.Groups["t"].Value, CurrentStyle()));
                    if (lm.Groups["u"].Length > 0) _console.Write(new Text($" ({lm.Groups["u"].Value})", _theme.Dim));
                    i += lm.Length;
                    continue;
                }
                if (!final && LinkPartialRx.IsMatch(text.AsSpan(i).ToString())) break; // maybe a link still streaming in
            }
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
        if (_tableLine)
        {
            _table.Add(text);
            ResetLine();
            return;
        }
        FlushTable();
        if (_fenceLine)
        {
            _console.Write(new Text(text, _theme.Dim));
            if (!_inFence)
            {
                var tag = text.Trim().TrimStart('`').Trim();
                var name = tag.Split([' ', '{', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                _langEmpty = name.Length == 0;
                _lang = name.Length == 0 ? Lang.Unknown : LangMap.GetValueOrDefault(name, Lang.Unknown);
            }
            _inFence = !_inFence;
        }
        else if (_inFence)
        {
            WriteHighlighted(text);
        }
        else if (!_prefixDone && HRuleRx.IsMatch(text.Trim()))
        {
            WriteRule();
        }
        else
        {
            Flush(final: true);
        }
        _console.WriteLine();
        ResetLine();
    }

    private void ResetLine()
    {
        _line.Clear();
        _emitted = 0;
        _prefixDone = false;
        _bold = _italic = _code = false;
        _base = null;
        _decided = false;
        _fenceLine = false;
        _tableLine = false;
    }

    private void WriteRule() =>
        _console.Write(new Text(new string(_theme.Rule[0], Math.Clamp(_console.Profile.Width - 1, 3, 60)), _theme.Dim));

    // ---- tables ----

    private static string[] SplitRow(string raw)
    {
        var t = raw.Trim();
        if (t.StartsWith('|')) t = t[1..];
        if (t.EndsWith('|')) t = t[..^1];
        return t.Split('|').Select(c => c.Trim()).ToArray();
    }

    private static string StripInline(string cell) =>
        InlineLinkRx.Replace(cell.Replace("**", "").Replace("`", ""), m => m.Groups[2].Length > 0 ? $"{m.Groups[1].Value} ({m.Groups[2].Value})" : m.Groups[1].Value);

    private void FlushTable()
    {
        if (_table.Count == 0) return;
        var raw = _table.ToList();
        _table.Clear();
        var rows = raw.Select(SplitRow).ToList();
        var isSep = rows.Select(r => r.Length > 0 && r.All(c => TableSepRx.IsMatch(c))).ToArray();
        var cols = rows.Max(r => r.Length);
        var cells = rows.Select(r => Enumerable.Range(0, cols).Select(i => i < r.Length ? StripInline(r[i]) : "").ToArray()).ToList();
        var widths = new int[cols];
        for (var r = 0; r < cells.Count; r++)
            if (!isSep[r]) for (var c = 0; c < cols; c++) widths[c] = Math.Max(widths[c], cells[r][c].Length);
        for (var c = 0; c < cols; c++) widths[c] = Math.Max(widths[c], 1);
        var avail = Math.Max(20, _console.Profile.Width - 1);
        const int sepW = 3;
        while (widths.Sum() + sepW * (cols - 1) > avail)
        {
            var big = Array.IndexOf(widths, widths.Max());
            if (widths[big] <= 4) break;
            widths[big]--;
        }
        var vbar = _theme.Unicode ? " │ " : " | ";
        var cross = _theme.Unicode ? "─┼─" : "-+-";
        var hasHeader = isSep.Length > 1 && isSep[1];
        for (var r = 0; r < cells.Count; r++)
        {
            if (isSep[r])
            {
                _console.Write(new Text(string.Join(cross, widths.Select(w => new string(_theme.Rule[0], w))), _theme.Dim));
            }
            else
            {
                var style = r == 0 && hasHeader ? _theme.Plain.Combine(new Style(decoration: Decoration.Bold)) : _theme.Plain;
                for (var c = 0; c < cols; c++)
                {
                    if (c > 0) _console.Write(new Text(vbar, _theme.Dim));
                    var cell = cells[r][c].Length > widths[c] ? Truncate(cells[r][c], widths[c]) : cells[r][c];
                    _console.Write(new Text(c < cols - 1 ? cell.PadRight(widths[c]) : cell, style));
                }
            }
            _console.WriteLine();
        }
    }

    // ---- code highlighting ----

    private static bool LooksLikeCode(string line) => line.IndexOfAny([';', '{', '}', '(', ')', '=', '<', '>']) >= 0 || line.Contains("//", StringComparison.Ordinal);

    private void WriteHighlighted(string code)
    {
        var lang = _lang;
        if (lang == Lang.Unknown) lang = !_langEmpty || LooksLikeCode(code) ? Lang.Generic : Lang.Plain;
        switch (lang)
        {
            case Lang.Plain:
                _console.Write(new Text(code, _theme.Code));
                return;
            case Lang.Diff:
                var t = code;
                var style = t.StartsWith("+++", StringComparison.Ordinal) || t.StartsWith("---", StringComparison.Ordinal) || t.StartsWith("@@", StringComparison.Ordinal) || t.StartsWith("diff ", StringComparison.Ordinal) ? _theme.Hunk
                    : t.StartsWith('+') ? _theme.Added
                    : t.StartsWith('-') ? _theme.Removed
                    : _theme.Code;
                _console.Write(new Text(code, style));
                return;
        }
        var (rx, kw) = lang switch
        {
            Lang.CLike => (CLikeRx, CLikeKeywords),
            Lang.Python => (PythonRx, PythonKeywords),
            Lang.Json => (JsonRx, JsonKeywords),
            Lang.Hash => (HashRx, (HashSet<string>?)null),
            _ => (GenericRx, GenericKeywords),
        };
        var pos = 0;
        foreach (Match m in rx.Matches(code))
        {
            if (m.Index > pos) _console.Write(new Text(code[pos..m.Index], _theme.Code));
            var st = m.Groups["c"].Success ? _theme.Comment
                : m.Groups["s"].Success ? _theme.StringLiteral
                : m.Groups["n"].Success ? _theme.Number
                : kw is not null && kw.Contains(m.Value) ? _theme.Keyword : _theme.Code;
            _console.Write(new Text(m.Value, st));
            pos = m.Index + m.Length;
        }
        if (pos < code.Length) _console.Write(new Text(code[pos..], _theme.Code));
    }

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
                _console.Write(new Text($"{s.ToolName}{args}{dur}", _theme.Dim));
                break;
            default:
                _console.Write(new Text($"{_theme.Cross} {s.ToolName}{args} failed", _theme.Error));
                if (!string.IsNullOrWhiteSpace(s.Error)) _console.Write(new Text($": {Truncate(s.Error!, 160)}", _theme.Error));
                _console.Write(new Text(dur, _theme.Dim));
                break;
        }
        _console.WriteLine();
    }

    /// <summary>Collapsed line for a run of successful calls of the same tool, e.g. "✓ read_file ×5".</summary>
    public void RenderToolGroup(string toolName, int count)
    {
        _console.Write(new Text($"{_theme.Check} ", _theme.Success));
        _console.Write(new Text($"{toolName} {(_theme.Unicode ? "×" : "x")}{count}", _theme.Dim));
        _console.WriteLine();
    }

    /// <summary>Moves the cursor to the start of the line <c>rows</c> above and erases from there down.</summary>
    public void RewindLines(int rows) => _console.Profile.Out.Writer.Write($"\u001b[{rows}F\u001b[J");

    /// <summary>Text width of the completed-call line (used to decide whether it fits in a single terminal row).</summary>
    public int CompletedLineWidth(ToolCallStatus s)
    {
        var args = string.IsNullOrWhiteSpace(s.ArgumentsSummary) ? "" : $"({Truncate(s.ArgumentsSummary!, 80)})";
        var dur = s.Duration is { } d ? $" {FormatDuration(d)}" : "";
        return 2 + s.ToolName.Length + args.Length + dur.Length;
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
        var done = todos.Count(t => t.Status == TodoStatus.Done);
        _console.Write(new Text($"Todos {done}/{todos.Count}", _theme.Dim));
        _console.WriteLine();
        foreach (var t in todos)
        {
            _console.Write(new Padder(new Text($"{TodoGlyph(t.Status)} {t.Text}", TodoStyle(t.Status)), new Padding(2, 0, 0, 0)));
        }
    }

    /// <summary>One-line update when a single todo changed status: "✓ title (3/7)".</summary>
    public void RenderTodoChange(TodoItem item, int done, int total)
    {
        _console.Write(new Text($"{TodoGlyph(item.Status)} {item.Text} ({done}/{total})", TodoStyle(item.Status)));
        _console.WriteLine();
    }

    private string TodoGlyph(TodoStatus st) => st switch
    {
        TodoStatus.Done => _theme.Check,
        TodoStatus.InProgress => _theme.Unicode ? "▸" : ">",
        _ => _theme.Unicode ? "○" : "[ ]",
    };

    private Style TodoStyle(TodoStatus st) => st switch
    {
        TodoStatus.Done => _theme.Dim,
        TodoStatus.InProgress => _theme.Accent,
        _ => _theme.Plain,
    };

    public static string FormatDuration(TimeSpan d) =>
        d.TotalSeconds < 1 ? $"{d.TotalMilliseconds:0}ms" : d.TotalMinutes < 1 ? $"{d.TotalSeconds:0.0}s" : $"{(int)d.TotalMinutes}m{d.Seconds:00}s";

    internal static string Truncate(string s, int max)
    {
        s = s.ReplaceLineEndings(" ");
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
