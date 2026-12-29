using System.Text;

namespace Ass.Cli.Ui;

/// <summary>One terminal row of the entry. <paramref name="Wraps"/>: the row is full and the text goes on in the next one without a line break.</summary>
internal readonly record struct InputRow(string Text, bool Wraps);

/// <summary>
/// The entry as terminal rows, and the cell of the cursor. Widths are terminal cells: a wide character takes two, a combining mark none.
/// A row filled to its last column is always followed by another one, because that is where the next character goes; so the cursor
/// always has a column of its own.
/// </summary>
internal sealed record InputLayout(IReadOnlyList<InputRow> Rows, int CursorRow, int CursorCol, int EndCol)
{
    /// <param name="prompt">May contain ANSI styling (dropped when the prompt itself does not fit in a row).</param>
    /// <param name="continuation">Written before every line of the text but the first.</param>
    /// <param name="label">What is shown for a character that stands for something else (a collapsed paste); null for an ordinary character.</param>
    public static InputLayout Build(string prompt, string continuation, string text, int pos, int width, Func<char, string?> label)
    {
        var rows = new List<InputRow>();
        var row = new StringBuilder();
        var col = 0;
        int cursorRow = 0, cursorCol = 0;

        Prompt(prompt);
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (c == '\n')
            {
                if (i == pos) Mark();
                Break(false);
                Prompt(continuation);
                i++;
                continue;
            }
            if (label(c) is { } shown)
            {
                if (i == pos) Mark();
                foreach (var rune in shown.EnumerateRunes()) Put(rune.ToString(), Cells(rune), -1);
                i++;
                continue;
            }
            Rune.DecodeFromUtf16(text.AsSpan(i), out var r, out var used);
            // a tab moves the cursor by an amount that depends on the terminal, so it is shown as spaces
            if (c == '\t') for (var n = 0; n < 4; n++) Put(" ", 1, n == 0 ? i : -1);
            else Put(r.ToString(), Cells(r), i);
            i += used;
        }
        if (pos >= text.Length) Mark();
        rows.Add(new(row.ToString(), false));
        return new(rows, cursorRow, cursorCol, col);

        void Mark() { cursorRow = rows.Count; cursorCol = col; }

        void Break(bool wraps) { rows.Add(new(row.ToString(), wraps)); row.Clear(); col = 0; }

        void Put(string s, int cells, int index)
        {
            // A wide character that does not fit in the last column goes to the next row; the blank makes every terminal wrap there.
            if (col + cells > width && col > 0) { row.Append(' ', width - col); Break(true); }
            if (index == pos) Mark();
            row.Append(s);
            col += cells;
            if (col >= width) Break(true);
        }

        void Prompt(string p)
        {
            var cells = LineEditor.VisibleLength(p);
            if (cells < width) { row.Append(p); col = cells; return; }
            foreach (var rune in LineEditor.StripAnsi(p).EnumerateRunes()) Put(rune.ToString(), Cells(rune), -1);
        }
    }

    /// <summary>ASCII and Latin letters: one cell, and never joined with the character before.</summary>
    public static bool IsNarrow(int c) => c is >= 0x20 and < 0x7f or >= 0xa0 and < 0x300;

    /// <summary>Cells of one character. The common ones are answered here, since this runs for the whole entry at every redraw.</summary>
    public static int Cells(Rune rune) => IsNarrow(rune.Value) ? 1 : Math.Max(0, Band.Cells(rune.ToString()));
}
