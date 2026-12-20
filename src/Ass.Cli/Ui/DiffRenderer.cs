using System.Globalization;
using System.Text.RegularExpressions;
using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>Colourised unified diff with line numbers and collapsing of long diffs.</summary>
public sealed partial class DiffRenderer
{
    public const int DefaultMaxLines = 60;

    /// <summary>Shared width of the approval banner and the tinted diff lines, so their edges line up.</summary>
    public static int ContentWidth(IAnsiConsole console) => Math.Clamp(console.Profile.Width - 1, 20, 110);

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
                _console.Write(new Text($"{_theme.Ellipsis} {hidden} more lines (expand to see the full diff)", _theme.Dim));
                _console.WriteLine();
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
                WriteTinted($"{"",5} {newNo,5} ", line, _theme.AddedLine);
                newNo++;
            }
            else if (line.StartsWith('-'))
            {
                WriteTinted($"{oldNo,5} {"",5} ", line, _theme.RemovedLine);
                oldNo++;
            }
            else if (line.StartsWith('\\'))
            {
                Write($"{"",11}{line}", _theme.Dim);
            }
            else
            {
                _console.Write(new Text($"{oldNo,5} {newNo,5} ", _theme.Dim));
                _console.Write(new Text(line, _theme.Plain));
                _console.WriteLine();
                oldNo++;
                newNo++;
            }
        }
        return 0;
    }

    /// <summary>Gutter in the dim style, then the changed line padded to a fixed width so its background reads as a band.</summary>
    private void WriteTinted(string gutter, string line, Style style)
    {
        var width = Math.Max(1, ContentWidth(_console) - gutter.Length);
        _console.Write(new Text(gutter, _theme.Dim));
        _console.Write(new Text(_theme.UseColor && line.Length < width ? line.PadRight(width) : line, style));
        _console.WriteLine();
    }

    private void Write(string text, Style style)
    {
        _console.Write(new Text(text, style));
        _console.WriteLine();
    }

    [GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")]
    private static partial Regex HunkRegex();
}
