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

    private const string CLikePattern = "(?<c>//.*$)|" + StrPart + "|" + NumPart + "|" + WordPart;
    private const string PythonPattern = "(?<c>#.*$)|" + StrPart + "|" + NumPart + "|" + WordPart;
    private const string GenericPattern = "(?<c>//.*$|#.*$)|" + StrPart + "|" + NumPart + "|" + WordPart;
    private const string HashPattern = "(?<c>#.*$)|" + StrPart;
    private const string JsonPattern = StrPart + "|" + NumPart + "|" + WordPart;

    /// <summary>
    /// Longest link text (between the brackets) that is still treated as a link. It bounds how long an unclosed "[" can hold back
    /// the rest of a streamed line; a longer bracket run is written as plain text.
    /// </summary>
    internal const int MaxLinkText = 80;

    [GeneratedRegex(CLikePattern, RegexOptions.CultureInvariant)] private static partial Regex CLikeRx();
    [GeneratedRegex(PythonPattern, RegexOptions.CultureInvariant)] private static partial Regex PythonRx();
    [GeneratedRegex(GenericPattern, RegexOptions.CultureInvariant)] private static partial Regex GenericRx();
    [GeneratedRegex(HashPattern, RegexOptions.CultureInvariant)] private static partial Regex HashRx();
    [GeneratedRegex(JsonPattern, RegexOptions.CultureInvariant)] private static partial Regex JsonRx();
    [GeneratedRegex("""\G\[(?<t>[^\]\n]{0,80})\]\((?<u>[^)\s]*)\)""", RegexOptions.CultureInvariant)] private static partial Regex LinkRx();
    // Every proper prefix of a link (and nothing else), so a decision made on a partial line never changes when more text arrives.
    [GeneratedRegex("""\G\[[^\]\n]{0,80}(?:\](?:\([^)\s]*)?)?$""", RegexOptions.CultureInvariant)] private static partial Regex LinkPartialRx();
    [GeneratedRegex("""\[([^\]\n]*)\]\(([^)\s]*)\)""", RegexOptions.CultureInvariant)] private static partial Regex InlineLinkRx();
    [GeneratedRegex("""^(\d{1,3})([.)]) """, RegexOptions.CultureInvariant)] private static partial Regex NumberedRx();
    [GeneratedRegex("""^\d{1,3}[.)]?$""", RegexOptions.CultureInvariant)] private static partial Regex NumberHoldRx();
    [GeneratedRegex("""^(?:-{3,}|\*{3,}|_{3,})$""", RegexOptions.CultureInvariant)] private static partial Regex HRuleRx();
    [GeneratedRegex("""^:?-+:?$""", RegexOptions.CultureInvariant)] private static partial Regex TableSepRx();

    /// <summary>
    /// Several styled runs written with a single console write. Plain runs are passed through as they are (the terminal wraps them, as
    /// it did when they arrived one character at a time); parts marked <c>wrap</c> are rendered as a <see cref="Text"/>, exactly as
    /// when each of them was its own write.
    /// </summary>
    private sealed class Batch : IRenderable
    {
        private readonly List<(string Text, Style Style, bool Wrap)> _parts = [];
        private bool _newLine;

        public bool IsEmpty => _parts.Count == 0 && !_newLine;

        public void Add(string text, Style style, bool wrap = false)
        {
            if (text.Length > 0) _parts.Add((text, style, wrap));
        }

        public void NewLine() => _newLine = true;

        /// <summary>Turns the line into rows on the background of <paramref name="block"/>, each padded to <paramref name="width"/> cells.</summary>
        public void ToBlockRows(Style block, int width)
        {
            var source = _parts.ToList();
            _parts.Clear();
            var used = 0;
            foreach (var (text, style, _) in source)
            {
                var on = Theme.On(style, block);
                foreach (var rune in Band.ExpandTabs(text).EnumerateRunes())
                {
                    var s = rune.ToString();
                    var cells = Band.Cells(s);
                    if (used + cells > width)
                    {
                        Add(new string(' ', width - used), block);
                        Add("\n", Style.Plain);
                        used = 0;
                    }
                    if (_parts.Count > 0 && _parts[^1] is var last && last.Style.Equals(on) && last.Text != "\n") _parts[^1] = (last.Text + s, on, false);
                    else Add(s, on);
                    used += cells;
                }
            }
            Add(new string(' ', width - used), block);
        }

        public Measurement Measure(RenderOptions options, int maxWidth) => new(0, maxWidth);

        public IEnumerable<Segment> Render(RenderOptions options, int maxWidth)
        {
            foreach (var (text, style, wrap) in _parts)
            {
                if (text == "\n") { yield return Segment.LineBreak; continue; }
                if (!wrap) { yield return new Segment(text, style); continue; }
                foreach (var seg in ((IRenderable)new Text(text, style)).Render(options, maxWidth)) yield return seg;
            }
            if (_newLine)
                foreach (var seg in ((IRenderable)Text.NewLine).Render(options, maxWidth)) yield return seg;
        }
    }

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
    private Batch? _head;   // list / heading marker of the current line, written together with the first text after it
    private bool _tableLine;
    private readonly List<string> _table = [];
    private Lang _lang = Lang.Unknown;
    private bool _langEmpty;
    private bool _wrote;        // the current message has visible content
    private int _blankLines;    // blank prose lines held back until more content follows

    public StreamingRenderer(IAnsiConsole console, Theme theme)
    {
        _console = console;
        _theme = theme;
    }

    public bool InCodeBlock => _inFence;

    /// <summary>
    /// Appends a streamed text delta. Prose is written once per delta (what can already be decided; a trailing "*", a link or a
    /// code fence that is still arriving is held back); code is highlighted line by line.
    /// </summary>
    public void Append(string delta)
    {
        var touched = false;
        foreach (var c in delta)
        {
            if (c == '\r') continue;
            if (c == '\n') { EndLine(); touched = false; continue; }
            _line.Append(c);
            touched = true;
            if (_decided) continue;
            Decide();
            if (!_decided) continue;
            if (!_tableLine) FlushTable();      // a table ends with the first line that is not a row, before any of that line is written
            BeginContent();
            if (IsProse) BeginProse();
        }
        if (touched && _decided && IsProse) Flush(final: false);
    }

    private bool IsProse => !_fenceLine && !_inFence && !_tableLine;

    /// <summary>Called before visible content: writes the blank lines held back since the previous content.</summary>
    private void BeginContent()
    {
        _wrote = true;
        for (; _blankLines > 0; _blankLines--) _console.WriteLine();
    }

    /// <summary>Flushes any partial line and ends the message. Blank lines at the start and the end of a message are never written.</summary>
    public void Complete()
    {
        if (_line.Length > 0 || _emitted > 0) EndLine();
        FlushTable();
        _inFence = false;
        _wrote = false;
        _blankLines = 0;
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
        if (NumberHoldRx().IsMatch(t)) return; // possible numbered list marker
        if (t == ">") return; // block quote marker: wait for the space, or the line is decided before BeginProse can see "> "
        _decided = true;
    }

    /// <summary>
    /// Start of a prose line: recognises the list / heading marker from the text seen when the line was decided (or the whole line when
    /// it ends undecided) and queues it for the next write.
    /// </summary>
    private void BeginProse()
    {
        _prefixDone = true;
        var text = _line.ToString();
        var n = text.Length - text.TrimStart().Length;
        var rest = text[n..];
        if (rest.Length >= 2 && (rest[0] is '-' or '*') && rest[1] == ' ')
        {
            (_head ??= new Batch()).Add(new string(' ', n) + (_theme.Unicode ? "•" : "-") + " ", _theme.Accent, wrap: true);
            _emitted = n + 2;
        }
        else if (NumberedRx().Match(rest) is { Success: true } nm)
        {
            (_head ??= new Batch()).Add(new string(' ', n) + nm.Groups[1].Value + nm.Groups[2].Value + " ", _theme.Dim, wrap: true);
            _emitted = n + nm.Length;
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
            if (h <= 6 && h < rest.Length && rest[h] == ' ') _emitted = n + h + 1;
        }
        else if (rest.StartsWith("> ", StringComparison.Ordinal))
        {
            _base = _theme.Dim;
        }
    }

    /// <summary>
    /// Writes the part of the current prose line that has not been written yet, as one console write. Only the unwritten tail is
    /// looked at, and every decision depends on that tail alone, so the result does not depend on how the text was cut into deltas.
    /// </summary>
    private void Flush(bool final, bool newLine = false)
    {
        var batch = _head ?? new Batch();
        _head = null;
        var text = _line.ToString(_emitted, _line.Length - _emitted);
        var i = 0;
        var run = 0;
        void Emit()
        {
            if (i > run) batch.Add(text[run..i], CurrentStyle());
        }
        while (i < text.Length)
        {
            var ch = text[i];
            if (ch == '`') { Emit(); _code = !_code; run = ++i; continue; }
            if (ch == '[' && !_code)
            {
                if (LinkRx().Match(text, i) is { Success: true } lm)
                {
                    Emit();
                    batch.Add(lm.Groups["t"].Value, CurrentStyle(), wrap: true);
                    if (lm.Groups["u"].Length > 0) batch.Add($" ({lm.Groups["u"].Value})", _theme.Dim, wrap: true);
                    run = i += lm.Length;
                    continue;
                }
                if (!final && LinkPartialRx().IsMatch(text, i)) break; // maybe a link still streaming in
            }
            if (ch == '*' && !_code)
            {
                if (i + 1 >= text.Length && !final) break; // could be the start of "**"
                if (i + 1 < text.Length && text[i + 1] == '*') { Emit(); _bold = !_bold; run = i += 2; continue; }
                var next = i + 1 < text.Length ? text[i + 1] : ' ';
                if (_italic || !char.IsWhiteSpace(next)) { Emit(); _italic = !_italic; run = ++i; continue; }
            }
            i++;
        }
        Emit();
        _emitted += i;
        if (newLine) batch.NewLine();
        if (!batch.IsEmpty) _console.Write(batch);
    }

    private Style CurrentStyle()
    {
        var style = _code ? _theme.Accent : _base ?? _theme.Plain;
        var deco = (_bold ? Decoration.Bold : Decoration.None) | (_italic ? Decoration.Italic : Decoration.None);
        return deco == Decoration.None ? style : style.Combine(new Style(decoration: deco));
    }

    private void EndLine()
    {
        if (_tableLine)
        {
            _table.Add(_line.ToString());
            ResetLine();
            return;
        }
        FlushTable();
        if (!_inFence && string.IsNullOrWhiteSpace(_line.ToString()))
        {
            if (_wrote) _blankLines++;
            ResetLine();
            return;
        }
        BeginContent();
        if (_fenceLine)
        {
            var text = _line.ToString();
            var batch = new Batch();
            batch.Add(text, _theme.Dim, wrap: true);
            WriteCodeLine(batch);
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
            WriteHighlighted(_line.ToString());
        }
        else if (!_prefixDone && HRuleRx().IsMatch(_line.ToString().Trim()))
        {
            WriteRule();
            _console.WriteLine();
        }
        else
        {
            if (!_prefixDone) BeginProse();
            Flush(final: true, newLine: true);
        }
        ResetLine();
    }

    private void ResetLine()
    {
        _line.Clear();
        _emitted = 0;
        _prefixDone = false;
        _head = null;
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
        InlineLinkRx().Replace(cell.Replace("**", "").Replace("`", ""), m => m.Groups[2].Length > 0 ? $"{m.Groups[1].Value} ({m.Groups[2].Value})" : m.Groups[1].Value);

    private void FlushTable()
    {
        if (_table.Count == 0) return;
        var raw = _table.ToList();
        _table.Clear();
        var rows = raw.Select(SplitRow).ToList();
        var isSep = rows.Select(r => r.Length > 0 && r.All(c => TableSepRx().IsMatch(c))).ToArray();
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

    /// <summary>One line of a code block, tokens and line end in a single console write.</summary>
    private void WriteHighlighted(string code)
    {
        var batch = new Batch();
        Highlight(code, batch);
        WriteCodeLine(batch);
    }

    private void WriteCodeLine(Batch batch)
    {
        if (_theme.UseColor) batch.ToBlockRows(_theme.CodeBlock, Band.Width(_console));
        batch.NewLine();
        _console.Write(batch);
    }

    private void Highlight(string code, Batch batch)
    {
        var lang = _lang;
        if (lang == Lang.Unknown) lang = !_langEmpty || LooksLikeCode(code) ? Lang.Generic : Lang.Plain;
        switch (lang)
        {
            case Lang.Plain:
                batch.Add(code, _theme.Code, wrap: true);
                return;
            case Lang.Diff:
                var t = code;
                var style = t.StartsWith("+++", StringComparison.Ordinal) || t.StartsWith("---", StringComparison.Ordinal) || t.StartsWith("@@", StringComparison.Ordinal) || t.StartsWith("diff ", StringComparison.Ordinal) ? _theme.Hunk
                    : t.StartsWith('+') ? _theme.Added
                    : t.StartsWith('-') ? _theme.Removed
                    : _theme.Code;
                batch.Add(code, style, wrap: true);
                return;
        }
        var (rx, kw) = lang switch
        {
            Lang.CLike => (CLikeRx(), CLikeKeywords),
            Lang.Python => (PythonRx(), PythonKeywords),
            Lang.Json => (JsonRx(), JsonKeywords),
            Lang.Hash => (HashRx(), (HashSet<string>?)null),
            _ => (GenericRx(), GenericKeywords),
        };
        var pos = 0;
        foreach (Match m in rx.Matches(code))
        {
            if (m.Index > pos) batch.Add(code[pos..m.Index], _theme.Code, wrap: true);
            var st = m.Groups["c"].Success ? _theme.Comment
                : m.Groups["s"].Success ? _theme.StringLiteral
                : m.Groups["n"].Success ? _theme.Number
                : kw is not null && kw.Contains(m.Value) ? _theme.Keyword : _theme.Code;
            batch.Add(m.Value, st, wrap: true);
            pos = m.Index + m.Length;
        }
        if (pos < code.Length) batch.Add(code[pos..], _theme.Code, wrap: true);
    }

    // ---- tool status ----

    /// <summary>Left margin of everything about tool calls; the user's and the agent's text starts at column 0.</summary>
    public const int ToolIndent = 2;

    /// <summary>Writes a tool line behind the margin; the rows of a line that wraps keep the margin too.</summary>
    private void WriteToolLine(Paragraph line) => _console.Write(new Padder(line, new Padding(ToolIndent, 0, 0, 0)));

    /// <summary>The call as the user reads it: "Read src/a.cs" or, for a tool without wording of its own, "name(key=value)".</summary>
    internal static string Describe(ToolCallStatus s) =>
        !string.IsNullOrWhiteSpace(s.Target) ? $"{s.ToolName} {Truncate(s.Target, 80)}"
        : !string.IsNullOrWhiteSpace(s.ArgumentsSummary) ? $"{s.ToolName}({Truncate(s.ArgumentsSummary, 80)})"
        : s.ToolName;

    public void RenderToolCall(ToolCallStatus s)
    {
        var call = Describe(s);
        var dur = s.Duration is { } d ? $" {FormatDuration(d)}" : "";
        var line = new Paragraph();
        switch (s.State)
        {
            case ToolCallState.Started:
                line.Append($"{_theme.Bullet} {call} {_theme.Ellipsis}", _theme.Dim);
                break;
            case ToolCallState.Completed:
                line.Append($"{_theme.Check} ", _theme.Success);
                line.Append($"{call}{dur}", _theme.Dim);
                break;
            default:
                line.Append($"{_theme.Cross} {call} failed", _theme.Error);
                if (!string.IsNullOrWhiteSpace(s.Error)) line.Append($": {Truncate(s.Error!, 160)}", _theme.Error);
                line.Append(dur, _theme.Dim);
                break;
        }
        WriteToolLine(line);
    }

    /// <summary>
    /// The lines of a failed call's output that explain it, below its line and one step further in; each is cut to one row.
    /// <paramref name="hidden"/> further lines are announced with the command that shows them.
    /// </summary>
    public void RenderToolOutput(IReadOnlyList<string> lines, int hidden)
    {
        const int indent = 2 * ToolIndent;
        var width = Math.Max(10, _console.Profile.Width - indent - 1);
        var shown = hidden > 0 ? lines.Append($"{_theme.Ellipsis} {hidden} more {(hidden == 1 ? "line" : "lines")}: /output") : lines;
        foreach (var line in shown)
        {
            _console.Write(new Text(new string(' ', indent) + Band.Fit(Band.ExpandTabs(line), width, _theme.Ellipsis), _theme.Dim));
            _console.WriteLine();
        }
    }

    /// <summary>Collapsed line for a run of successful calls of the same tool, e.g. "✓ Read ×5".</summary>
    public void RenderToolGroup(string toolName, int count)
    {
        var line = new Paragraph();
        line.Append($"{_theme.Check} ", _theme.Success);
        line.Append($"{toolName} {(_theme.Unicode ? "×" : "x")}{count}", _theme.Dim);
        WriteToolLine(line);
    }

    /// <summary>Moves the cursor to the start of the line <c>rows</c> above and erases from there down.</summary>
    public void RewindLines(int rows) => _console.Profile.Out.Writer.Write($"\u001b[{rows}F\u001b[J");

    /// <summary>Text width of the completed-call line (used to decide whether it fits in a single terminal row).</summary>
    public int CompletedLineWidth(ToolCallStatus s)
    {
        var dur = s.Duration is { } d ? $" {FormatDuration(d)}" : "";
        return ToolIndent + 2 + Band.Cells(Describe(s)) + dur.Length;
    }

    /// <summary>Redraws a running tool as a single in-place line (no newline) with a spinner frame; <c>frame</c> null = static bullet.</summary>
    public void RenderToolRunning(ToolCallStatus s, int? frame)
    {
        var glyph = frame is { } f ? SpinnerGlyph(f) : _theme.Bullet;
        RenderInPlace(glyph, $" {Describe(s)} {_theme.Ellipsis}", ToolIndent);
    }

    /// <summary>Redraws the in-place "waiting for the model" line: spinner frame, label and, from one second on, the elapsed time.</summary>
    public void RenderThinking(int frame, TimeSpan elapsed)
    {
        var time = elapsed.TotalSeconds >= 1 ? $" {FormatDuration(TimeSpan.FromSeconds(Math.Floor(elapsed.TotalSeconds)))}" : "";
        RenderInPlace(SpinnerGlyph(frame), $" Thinking{_theme.Ellipsis}{time}");
    }

    private string SpinnerGlyph(int frame)
    {
        var frames = _theme.Unicode ? "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏" : "|/-\\";
        return frames[frame % frames.Length].ToString();
    }

    private void RenderInPlace(string glyph, string body, int indent = 0)
    {
        ClearLine();
        if (indent > 0) _console.Write(new Text(new string(' ', indent)));
        _console.Write(new Text(glyph, _theme.Accent));
        _console.Write(new Text(Truncate(body, Math.Max(10, _console.Profile.Width - 3 - indent)), _theme.Dim));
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
