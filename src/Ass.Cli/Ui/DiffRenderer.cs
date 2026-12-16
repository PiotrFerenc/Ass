using System.Globalization;
using System.Text.RegularExpressions;
using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>Colourised unified diff with line numbers and collapsing of long diffs.</summary>
public sealed partial class DiffRenderer
{
    public const int DefaultMaxLines = 60;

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
        var lines = diff.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var oldNo = 0;
        var newNo = 0;
        var shown = 0;
        foreach (var line in lines)
        {
            if (maxLines is { } max && shown >= max)
            {
                var hidden = lines.Length - shown;
                _console.Write(new Text($"{_theme.Ellipsis} {hidden} more lines (expand to see the full diff)", _theme.Dim));
                _console.WriteLine();
                return hidden;
            }
            shown++;

            var h = HunkRegex().Match(line);
            if (h.Success)
            {
                oldNo = int.Parse(h.Groups[1].Value, CultureInfo.InvariantCulture);
                newNo = int.Parse(h.Groups[2].Value, CultureInfo.InvariantCulture);
                Write(line, _theme.Hunk);
            }
            else if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal)
                     || line.StartsWith("diff ", StringComparison.Ordinal) || line.StartsWith("index ", StringComparison.Ordinal))
            {
                Write(line, _theme.Heading);
            }
            else if (line.StartsWith('+'))
            {
                Write($"{"",5} {newNo,5} {line}", _theme.Added);
                newNo++;
            }
            else if (line.StartsWith('-'))
            {
                Write($"{oldNo,5} {"",5} {line}", _theme.Removed);
                oldNo++;
            }
            else if (line.StartsWith('\\'))
            {
                Write($"{"",11}{line}", _theme.Dim);
            }
            else
            {
                Write($"{oldNo,5} {newNo,5} {line}", _theme.Plain);
                oldNo++;
                newNo++;
            }
        }
        return 0;
    }

    private void Write(string text, Style style)
    {
        _console.Write(new Text(text, style));
        _console.WriteLine();
    }

    [GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")]
    private static partial Regex HunkRegex();
}
