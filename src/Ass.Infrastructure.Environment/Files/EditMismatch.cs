using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ass.Infrastructure.Environment;

/// <summary>
/// Explains why the old text of an edit is not in the file, and shows the lines it was probably meant for, so that the next attempt can be
/// right without reading the file again. It never relaxes the match: an edit still applies to exactly the text it names.
/// </summary>
internal static partial class EditMismatch
{
    private const int MaxShownLines = 8, MaxShownLineChars = 200;
    /// <summary>Shorter lines ("{", "}", "else") occur everywhere and say nothing about the place.</summary>
    private const int MinAnchorChars = 5;

    /// <summary>The line number and tab that read_file puts before each line.</summary>
    [GeneratedRegex(@"^[ ]*\d+\t", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex LineNumber();

    /// <summary>The first line is a complete sentence of its own; the lines of the file, if any, follow. Both texts use '\n'.</summary>
    /// <param name="before">The text before the earlier edits of the same call.</param>
    public static string Describe(string rel, string text, string needle, string before)
    {
        var message = $"oldText was not found in '{rel}'";
        if (!ReferenceEquals(before, text) && before.Contains(needle, StringComparison.Ordinal))
            return $"{message}: an earlier edit of this call changed that text. Edits of one file apply in order, so match the text as the earlier edits leave it, or merge the edits.";

        var wanted = needle.Split('\n');
        if (wanted.All(l => l.Length == 0 || LineNumber().IsMatch(l)) && text.Contains(LineNumber().Replace(needle, ""), StringComparison.Ordinal))
            return $"{message}: it contains the line numbers that read_file shows. They are not part of the file; send the text without them.";

        var lines = text.Split('\n');
        if (Closest(lines, wanted) is not { } start) return $"{message}, nor anything similar. Read the file again before the next attempt.";

        var different = Enumerable.Range(0, wanted.Length).Where(i => !SameTrimmed(lines, start + i, wanted, i)).Select(i => (int?)i).FirstOrDefault();
        var from = Math.Max(0, start);
        var to = Math.Min(lines.Length, start + wanted.Length);
        var reason = different is null
            ? "differs only in whitespace (indentation, spaces at line ends or the final line break; search results do not show all of it)"
            : $"differs first at line {(start + different.Value + 1).ToString(CultureInfo.InvariantCulture)}";
        // A long block is shown around its first difference.
        if (different is { } d) from = Math.Clamp(start + d - MaxShownLines / 2, from, Math.Max(from, to - MaxShownLines));
        var end = Math.Min(to, from + MaxShownLines);

        var sb = new StringBuilder($"{message}. The closest place, {Range(Math.Max(0, start), to)}, {reason}. The file has (line number, tab, text):");
        for (var i = from; i < end; i++)
        {
            var line = lines[i];
            sb.Append(CultureInfo.InvariantCulture, $"\n{i + 1}\t").Append(line, 0, Math.Min(line.Length, MaxShownLineChars));
            if (line.Length > MaxShownLineChars) sb.Append(" [line cut]");
        }
        if (from > Math.Max(0, start) || end < to) sb.Append(CultureInfo.InvariantCulture, $"\n[only lines {from + 1}-{end} shown]");
        return sb.ToString();
    }

    private static string Range(int from, int to) => to - from <= 1
        ? string.Create(CultureInfo.InvariantCulture, $"line {from + 1}") : string.Create(CultureInfo.InvariantCulture, $"lines {from + 1}-{to}");

    /// <summary>
    /// The index of the file line that the first wanted line falls on (it can be negative when the file begins later), chosen by the number of
    /// equal lines; the first of equally good places. Null when no meaningful line is found.
    /// </summary>
    private static int? Closest(string[] lines, string[] wanted)
    {
        var anchors = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < wanted.Length; i++)
            if (wanted[i].Trim() is { Length: >= MinAnchorChars } key) anchors.TryAdd(key, i);
        if (anchors.Count == 0) return null;

        var votes = new Dictionary<int, int>();
        for (var i = 0; i < lines.Length; i++)
            if (anchors.TryGetValue(lines[i].Trim(), out var at)) votes[i - at] = votes.GetValueOrDefault(i - at) + 1;
        if (votes.Count > 0) return votes.OrderByDescending(v => v.Value).ThenBy(v => v.Key).First().Key;

        // The first and the last line of the old text may be parts of lines.
        foreach (var (key, at) in anchors.Where(a => a.Value == 0 || a.Value == wanted.Length - 1))
            if (Array.FindIndex(lines, l => l.Contains(key, StringComparison.Ordinal)) is >= 0 and var i) return i - at;
        return null;
    }

    /// <summary>Whether a wanted line matches apart from the whitespace around it; the first may begin and the last may end inside a line.</summary>
    private static bool SameTrimmed(string[] lines, int at, string[] wanted, int i)
    {
        var want = wanted[i].Trim();
        if (at < 0 || at >= lines.Length) return want.Length == 0;
        var line = lines[at].Trim();
        var (first, last) = (i == 0, i == wanted.Length - 1);
        return first && last ? line.Contains(want, StringComparison.Ordinal)
            : first ? line.EndsWith(want, StringComparison.Ordinal)
            : last ? line.StartsWith(want, StringComparison.Ordinal)
            : line == want;
    }
}
