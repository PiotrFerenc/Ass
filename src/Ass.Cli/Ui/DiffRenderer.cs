using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>
/// Shows text that contains unified diffs: line numbers, changed words, syntax colours, and a list of the files when there are several.
/// Long texts are collapsed. Without colours the lines are written as they are, behind their numbers.
/// </summary>
public sealed class DiffRenderer
{
    public const int DefaultMaxLines = 60;
    /// <summary>Files named in the list above a collapsed diff.</summary>
    private const int MaxListedFiles = 30;

    private readonly IAnsiConsole _console;
    private readonly Theme _theme;

    public DiffRenderer(IAnsiConsole console, Theme theme)
    {
        _console = console;
        _theme = theme;
    }

    /// <summary>A line that will be shown. <paramref name="Text"/> is ready for the terminal, so the marks refer to what is seen.</summary>
    private sealed record Row(DiffLineKind Kind, string Text, int Old, int New, CodeHighlighter? Code)
    {
        public List<(int Start, int End)>? Changed { get; set; }
    }

    /// <summary>Renders the diff. When it has more than <paramref name="maxLines"/> lines the rest is collapsed
    /// behind a hint; pass <c>null</c> to expand fully. Returns the number of hidden lines.</summary>
    /// <param name="fileList">False when the caller has already listed the files.</param>
    public int Render(string diff, int? maxLines = DefaultMaxLines, bool fileList = true)
    {
        var text = diff.AsSpan().TrimEnd("\r\n");
        if (fileList && DiffSummary.Of(text) is { Files.Count: > 1 } summary) WriteFiles(summary, maxLines is null ? int.MaxValue : MaxListedFiles);

        // Only the lines that are shown become strings; the collapsed rest of a large diff is just counted.
        var rows = new List<Row>();
        var scan = new DiffScanner(text);
        string? path = null;
        CodeHighlighter? code = null;
        while ((maxLines is not { } max || rows.Count < max) && scan.MoveNext())
        {
            if (_theme.UseColor && scan.Path != path) code = CodeHighlighter.For(path = scan.Path);
            rows.Add(new Row(scan.Kind, VisibleText.Line(scan.Line), scan.Old, scan.New, code));
        }
        if (_theme.UseColor) MarkChangedWords(rows);
        foreach (var row in rows) Write(row);
        return WriteHidden(scan.Remaining);
    }

    /// <summary>Renders text that is not a diff, whatever it looks like. Collapsing and the result are those of <see cref="Render"/>.</summary>
    public int RenderText(string text, int? maxLines = DefaultMaxLines)
    {
        var rest = text.AsSpan().TrimEnd('\n');
        for (var shown = 0; ; shown++)
        {
            if (shown == maxLines) return WriteHidden(rest.Count('\n') + 1);
            var end = rest.IndexOf('\n');
            WriteRow("  ", VisibleText.Line(end < 0 ? rest : rest[..end]), _theme.Plain, hang: 2);
            if (end < 0) return 0;
            rest = rest[(end + 1)..];
        }
    }

    private int WriteHidden(int hidden)
    {
        if (hidden > 0) WriteRow("", $"{_theme.Ellipsis} {hidden} more lines (expand to see everything)", _theme.Dim);
        return hidden;
    }

    private void WriteFiles(DiffSummary summary, int max)
    {
        void Line(string name, Style style, int added, int removed)
        {
            var (plus, minus) = ($"+{added}", $"-{removed}");
            var end = name.Length + 2;
            WriteRow("", $"{name}  {plus} {minus}", style, [(end, end + plus.Length, _theme.Added), (end + plus.Length + 1, end + plus.Length + 1 + minus.Length, _theme.Removed)]);
        }
        Line($"{summary.Files.Count} files", _theme.Heading, summary.Added, summary.Removed);
        foreach (var file in summary.Files.Take(max)) Line("  " + VisibleText.Line(file.Path), _theme.Plain, file.Added, file.Removed);
        if (summary.Files.Count > max) WriteRow("", $"  {_theme.Ellipsis} {summary.Files.Count - max} more files", _theme.Dim);
    }

    /// <summary>Compares the first removed line of a change with its first added line, the second with the second, and so on.</summary>
    private static void MarkChangedWords(List<Row> rows)
    {
        var removed = new Queue<Row>();
        var adding = false;
        foreach (var row in rows)
        {
            switch (row.Kind)
            {
                case DiffLineKind.Removed:
                    if (adding) removed.Clear();   // what is left had no counterpart
                    adding = false;
                    removed.Enqueue(row);
                    break;
                case DiffLineKind.Added:
                    adding = true;
                    if (removed.TryDequeue(out var old) && InlineDiff.Compare(old.Text[1..], row.Text[1..]) is { } marks) (old.Changed, row.Changed) = marks;
                    break;
                case DiffLineKind.NoNewline: break;   // stands between the two when the last line of a file changes
                default: removed.Clear(); break;
            }
        }
    }

    private void Write(Row row)
    {
        switch (row.Kind)
        {
            case DiffLineKind.Added: WriteCode($"{"",5} {row.New,5} ", row, _theme.AddedLine, _theme.AddedWord); break;
            case DiffLineKind.Removed: WriteCode($"{row.Old,5} {"",5} ", row, _theme.RemovedLine, _theme.RemovedWord); break;
            case DiffLineKind.Context: WriteCode($"{row.Old,5} {row.New,5} ", row, _theme.Plain, _theme.Plain); break;
            case DiffLineKind.NoNewline: WriteRow("", $"{"",11}{row.Text}", _theme.Dim); break;
            case DiffLineKind.Header: WriteRow("", row.Text, _theme.Heading); break;
            case DiffLineKind.Meta: WriteRow("", row.Text, _theme.Dim); break;
            case DiffLineKind.Hunk: WriteRow("", row.Text, _theme.Hunk); break;
            default: WriteRow("", row.Text, _theme.Plain); break;
        }
    }

    /// <summary>A changed word has its own text colour in place of the syntax colours, which are not readable on its stronger background.</summary>
    private void WriteCode(string gutter, Row row, Style line, Style word)
    {
        List<(int Start, int End, Style Style)>? spans = null;
        if (row.Code is not null && row.Text.Length is > 1 and <= InlineDiff.MaxLength)
        {
            spans = [];
            foreach (var (start, end, style) in row.Code.Tokens(row.Text[1..], _theme))
                spans.Add((start + 1, end + 1, line.Background == Color.Default ? style : Theme.On(style, line)));
        }
        foreach (var (start, end) in row.Changed ?? []) (spans ??= []).Add((start + 1, end + 1, word));
        WriteRow(gutter, row.Text, line, spans);
    }

    /// <summary>
    /// Gutter in the dim style, then the line; a line that does not fit continues on further rows below its own text (<paramref name="hang"/>
    /// cells further in). With colours every row is padded to the terminal width, so that the diff reads as one block.
    /// </summary>
    /// <param name="spans">Parts with another style; a later one covers an earlier one.</param>
    private void WriteRow(string gutter, string line, Style style, IReadOnlyList<(int Start, int End, Style Style)>? spans = null, int hang = 0)
    {
        Style Block(Style s) => _theme.UseColor && s.Background == Color.Default ? Theme.On(s, _theme.DiffBlock) : s;

        var styles = new Style[line.Length];
        Array.Fill(styles, Block(style));
        foreach (var (start, end, s) in spans ?? []) styles.AsSpan(start, end - start).Fill(Block(s));

        var width = Band.Width(_console) - gutter.Length - hang;
        var at = 0;
        foreach (var part in Band.Split(line, width))
        {
            var row = new Paragraph();
            if (gutter.Length > 0) row.Append(gutter, Block(_theme.Dim));
            for (var from = 0; from < part.Length;)
            {
                var to = from + 1;
                while (to < part.Length && styles[at + to].Equals(styles[at + from])) to++;
                row.Append(part[from..to], styles[at + from]);
                from = to;
            }
            var padding = _theme.UseColor ? Band.Width(_console) - gutter.Length - Band.Cells(part) : 0;
            if (padding > 0) row.Append(new string(' ', padding), Block(style));
            _console.Write(row);
            _console.WriteLine();
            if (at == 0) gutter = new string(' ', gutter.Length + hang);
            at += part.Length;
        }
    }
}
