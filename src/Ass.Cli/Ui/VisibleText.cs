using System.Globalization;
using System.Text;

namespace Ass.Cli.Ui;

/// <summary>
/// Text that comes from the model or from files and is shown for a decision. Characters that move the cursor, change colours, reorder the
/// line or have no picture of their own are written as &lt;U+001B&gt;, so that what is approved is what is seen.
/// </summary>
internal static class VisibleText
{
    /// <summary>One line, ready for the terminal: tabs as spaces, everything invisible spelled out.</summary>
    public static string Line(ReadOnlySpan<char> line)
    {
        var sb = new StringBuilder(line.Length);
        while (!line.IsEmpty)
        {
            var valid = Rune.DecodeFromUtf16(line, out var rune, out var used) == System.Buffers.OperationStatus.Done;
            if (valid && rune.Value == '\t') sb.Append(' ', 4);
            else if (valid && !IsHidden(rune)) sb.Append(line[..used]);
            else sb.Append(CultureInfo.InvariantCulture, $"<U+{(valid ? rune.Value : line[0]):X4}>");
            line = line[used..];
        }
        return sb.ToString();
    }

    private static bool IsHidden(Rune rune)
    {
        if (rune.Value is >= ' ' and < 0x7F) return false;
        if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return true;
        // Letters and marks by category, but drawn as nothing: fillers, blanks and variation selectors (the two that follow emoji are common and stay).
        return rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x2800 or 0x3164 or 0xFFA0
            or (>= 0x180B and <= 0x180F) or (>= 0xFE00 and <= 0xFE0D) or (>= 0xE0000 and <= 0xE0FFF);
    }
}
