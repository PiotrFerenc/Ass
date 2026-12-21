using System.Globalization;
using System.Text;

namespace Ass.Application.Features.Coverage;

/// <summary>The lines of one file a diff added or modified, numbered as in the NEW version of the file. Deleted files are not listed.</summary>
public sealed record ChangedFile(string Path, IReadOnlyList<int> Lines, bool IsNew);

/// <summary>
/// Reads the new-file side of a unified diff (git's format, with or without context lines): for every file that still exists after
/// the change, the line numbers that were added or modified. Renames are followed (the new name counts), deleted files and binary
/// files give nothing, the "\ No newline at end of file" marker is not a line. Pure and tolerant: text that is not a diff gives nothing.
/// </summary>
public static class ChangedLines
{
    public static IReadOnlyList<ChangedFile> Parse(string? diff)
    {
        var files = new List<ChangedFile>();
        if (string.IsNullOrEmpty(diff)) return files;

        string? path = null;
        var isNew = false;
        var lines = new List<int>();
        int oldLeft = 0, newLeft = 0, newLine = 0;

        void Flush()
        {
            if (path is not null) files.Add(new ChangedFile(path, lines, isNew));
            path = null; isNew = false; lines = []; oldLeft = newLeft = 0;
        }

        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            // Inside a hunk every line belongs to it until both sides are used up, whatever it looks like ("+++ x" can be added text).
            if (oldLeft > 0 || newLeft > 0)
            {
                if (line.Length == 0 || line[0] == ' ') { oldLeft--; newLeft--; newLine++; continue; }
                if (line[0] == '+') { if (newLeft > 0) { if (path is not null) lines.Add(newLine); newLine++; newLeft--; } continue; }
                if (line[0] == '-') { oldLeft--; continue; }
                if (line[0] == '\\') continue;
                oldLeft = newLeft = 0;   // not a hunk line: the header's counts were wrong, read on as headers
            }

            if (line.StartsWith("diff --git ", StringComparison.Ordinal)) { Flush(); continue; }
            if (line.StartsWith("new file mode", StringComparison.Ordinal)) { isNew = true; continue; }
            if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                if (path is not null && lines.Count > 0) Flush();   // a plain "diff -u" without "diff --git" lines
                if (Name(line[4..]) is null) isNew = true;          // "--- /dev/null"
                continue;
            }
            if (line.StartsWith("+++ ", StringComparison.Ordinal)) { path = Name(line[4..]); continue; }
            if (line.StartsWith("\\", StringComparison.Ordinal)) continue;   // "\ No newline at end of file" after the last hunk line
            if (line.StartsWith("@@ ", StringComparison.Ordinal) && Hunk(line) is { } h)
            {
                (oldLeft, newLine, newLeft) = h;   // a deleted file ("+++ /dev/null") has no new side, so nothing is recorded for it
            }
        }
        Flush();
        return files.Where(f => f.Lines.Count > 0 || f.IsNew).ToList();
    }

    /// <summary>"@@ -3,2 +5,4 @@" gives (old count 2, new start 5, new count 4); a missing count is 1.</summary>
    private static (int OldCount, int NewStart, int NewCount)? Hunk(string header)
    {
        var end = header.IndexOf(" @@", 3, StringComparison.Ordinal);
        if (end < 0) return null;
        var parts = header[3..end].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts[0].Length < 2 || parts[0][0] != '-' || parts[1].Length < 2 || parts[1][0] != '+') return null;
        if (Range(parts[0][1..]) is not { } o || Range(parts[1][1..]) is not { } n) return null;
        return (o.Count, n.Start, n.Count);
    }

    private static (int Start, int Count)? Range(string text)
    {
        var comma = text.IndexOf(',');
        var count = 1;
        if (!int.TryParse(comma < 0 ? text : text[..comma], NumberStyles.None, CultureInfo.InvariantCulture, out var start)) return null;
        if (comma >= 0 && !int.TryParse(text[(comma + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out count)) return null;
        return (start, count);
    }

    /// <summary>The path of a "---"/"+++" line without its "a/" or "b/" prefix; null for /dev/null. Handles git's quoted form and a trailing tab.</summary>
    private static string? Name(string text)
    {
        var tab = text.IndexOf('\t');
        if (tab >= 0 && !text.StartsWith('"')) text = text[..tab];
        text = text.TrimEnd();
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') text = Unquote(text[1..^1]);
        if (text == "/dev/null") return null;
        if (text.StartsWith("a/", StringComparison.Ordinal) || text.StartsWith("b/", StringComparison.Ordinal)) text = text[2..];
        return text.Length == 0 ? null : text;
    }

    /// <summary>Undoes git's C-style quoting: \\, \", \t, \n and octal bytes (\303\263) that together form UTF-8.</summary>
    private static string Unquote(string s)
    {
        var bytes = new List<byte>(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c != '\\' || i + 1 >= s.Length)
            {
                var pair = char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]);
                bytes.AddRange(Encoding.UTF8.GetBytes(pair ? s.Substring(i, 2) : c.ToString()));
                if (pair) i++;
                continue;
            }
            var n = s[++i];
            if (n is >= '0' and <= '7')
            {
                var value = 0;
                var digits = 0;
                while (digits < 3 && i < s.Length && s[i] is >= '0' and <= '7') { value = value * 8 + (s[i] - '0'); i++; digits++; }
                i--;
                bytes.Add((byte)value);
            }
            else bytes.Add(n switch { 't' => (byte)'\t', 'n' => (byte)'\n', 'r' => (byte)'\r', _ => (byte)n });
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
