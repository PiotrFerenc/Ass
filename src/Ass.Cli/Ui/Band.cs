using System.Globalization;
using System.Text;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Ass.Cli.Ui;

/// <summary>Lines with a background that span the whole terminal, like the status bar. Widths are terminal cells, not characters.</summary>
internal static class Band
{
    /// <summary>The same width as the status bar.</summary>
    public static int Width(IAnsiConsole console) => Math.Max(20, console.Profile.Width);

    public static int Cells(string text) => new Segment(text).CellCount();

    public static string Pad(string text, int width) => text + new string(' ', Math.Max(0, width - Cells(text)));

    /// <summary>A tab moves the cursor by an amount the padding cannot know, so it is written as spaces.</summary>
    public static string ExpandTabs(string text) => text.Replace("\t", "    ");

    /// <summary>Cuts the text to <paramref name="width"/> cells, ending with the ellipsis when something was cut.</summary>
    public static string Fit(string text, int width, string ellipsis)
    {
        if (Cells(text) <= width) return text;
        var room = width - Cells(ellipsis);
        return room > 0 ? Split(text, room).First() + ellipsis : Split(text, Math.Max(1, width)).First();
    }

    /// <summary>
    /// Splits the text into rows of at most <paramref name="width"/> cells; an empty text is one empty row. Joined emoji and combined
    /// characters stay whole: their width is not the sum of their parts.
    /// </summary>
    public static IEnumerable<string> Split(string text, int width)
    {
        var row = new StringBuilder();
        var used = 0;
        for (var elements = StringInfo.GetTextElementEnumerator(text); elements.MoveNext();)
        {
            var s = elements.GetTextElement();
            var cells = Cells(s);
            if (used + cells > width && row.Length > 0)
            {
                yield return row.ToString();
                row.Clear();
                used = 0;
            }
            row.Append(s);
            used += cells;
        }
        yield return row.ToString();
    }

    /// <summary>Like <see cref="Split"/>, but breaks between words; only a word longer than a row is cut.</summary>
    public static List<string> Wrap(string text, int width)
    {
        if (Cells(text) <= width) return [text];
        var rows = new List<string>();
        var row = new StringBuilder();
        var used = 0;
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var cells = Cells(word);
            if (row.Length > 0 && used + 1 + cells <= width) { row.Append(' ').Append(word); used += 1 + cells; continue; }
            if (row.Length > 0) rows.Add(row.ToString());
            row.Clear();
            var rest = word;
            if (cells > width)
            {
                var pieces = Split(word, width).ToList();
                rows.AddRange(pieces[..^1]);
                rest = pieces[^1];
                cells = Cells(rest);
            }
            row.Append(rest);
            used = cells;
        }
        if (row.Length > 0 || rows.Count == 0) rows.Add(row.ToString());
        return rows;
    }
}
