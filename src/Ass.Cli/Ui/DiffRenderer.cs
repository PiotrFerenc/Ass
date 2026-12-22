using System.Globalization;
using System.Text.RegularExpressions;
using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>Colourised unified diff with line numbers and collapsing of long diffs.</summary>
public sealed partial class DiffRenderer
{
    public const int DefaultMaxLines = 60;

    /// <summary>The characters string.ReplaceLineEndings and span.EnumerateLines treat as line ends.</summary>
    internal const string LineEndings = "\r\n\f\u0085\u2028\u2029";

    private readonly IAnsiConsole _console;
    private readonly Theme _theme;

    public DiffRenderer(IAnsiConsole console, Theme theme)
    {
        _console = console;
        _theme = theme;
    }

    /// <summary>Renders the diff. When it has more than <paramref name="maxLines"/> lines the rest is collapsed
    /// behind a hint; pass <c>null</c> to expand fully. Returns the number of hidden lines.</summary>
    public int Render(string diff, int? maxLines = DefaultMaxLines)
    {
        // Only the lines that are shown become strings; the collapsed rest of a large diff is just counted.
        var text = diff.AsSpan().TrimEnd(LineEndings);
        var oldNo = 0;
        var newNo = 0;
        var shown = 0;
        var lines = text.EnumerateLines();
        while (lines.MoveNext())
        {
            if (maxLines is { } max && shown >= max)
            {
                var hidden = 1;
                while (lines.MoveNext()) hidden++;
                Write($"{_theme.Ellipsis} {hidden} more lines (expand to see the full diff)", _theme.Dim);
                return hidden;
            }
            shown++;
            var line = lines.Current.ToString();

            var h = line.StartsWith("@@", StringComparison.Ordinal) ? HunkRegex().Match(line) : Match.Empty;
            if (h.Success)
            {
                oldNo = int.Parse(h.Groups[1].Value, CultureInfo.InvariantCulture);
                newNo = int.Parse(h.Groups[2].Value, CultureInfo.InvariantCulture);
                Write(line, _theme.Hunk);
            }
            else if (line.StartsWith("index ", StringComparison.Ordinal))
            {
                Write(line, _theme.Dim);
            }
            else if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal)
                     || line.StartsWith("diff ", StringComparison.Ordinal))
            {
                Write(line, _theme.Heading);
            }
            else if (line.StartsWith('+'))
            {
                WriteRow($"{"",5} {newNo,5} ", line, _theme.AddedLine);
                newNo++;
            }
            else if (line.StartsWith('-'))
            {
                WriteRow($"{oldNo,5} {"",5} ", line, _theme.RemovedLine);
                oldNo++;
            }
            else if (line.StartsWith('\\'))
            {
                Write($"{"",11}{line}", _theme.Dim);
            }
            else
            {
                WriteRow($"{oldNo,5} {newNo,5} ", line, _theme.Plain);
                oldNo++;
                newNo++;
            }
        }
        return 0;
    }

    /// <summary>
    /// Gutter in the dim style, then the line. With colours every row is padded to the terminal width, so the diff reads as one block,
    /// and a line that does not fit continues on further rows below its own text.
    /// </summary>
    private void WriteRow(string gutter, string line, Style style)
    {
        if (!_theme.UseColor)
        {
            if (gutter.Length > 0) _console.Write(new Text(gutter, _theme.Dim));
            _console.Write(new Text(line, style));
            _console.WriteLine();
            return;
        }
        if (style.Background == Color.Default) style = Theme.On(style, _theme.DiffBlock);
        var width = Band.Width(_console) - gutter.Length;
        foreach (var row in Band.Split(Band.ExpandTabs(line), width))
        {
            if (gutter.Length > 0) _console.Write(new Text(gutter, Theme.On(_theme.Dim, _theme.DiffBlock)));
            _console.Write(new Text(Band.Pad(row, width), style));
            _console.WriteLine();
            gutter = new string(' ', gutter.Length);
        }
    }

    private void Write(string text, Style style) => WriteRow("", text, style);

    [GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")]
    private static partial Regex HunkRegex();
}
