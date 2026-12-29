using System.Globalization;
using Ass.Cli.Ui.Commands;

namespace Ass.Cli.Ui;

internal enum DiffLineKind
{
    /// <summary>Not part of a diff: a commit message, a list of files, a note between two diffs.</summary>
    Text,
    /// <summary>"diff --git", "---" and "+++".</summary>
    Header,
    /// <summary>What git writes between "diff --git" and the hunks: index, modes, renames, binary files.</summary>
    Meta,
    Hunk, Added, Removed, Context,
    /// <summary>"\ No newline at end of file".</summary>
    NoNewline,
}

/// <summary>
/// Reads text that contains unified diffs line by line, without allocating. A line is a change only inside a hunk, and the hunk header says how
/// many lines that is: so "--- x" in a hunk is a removed line, and a list item "- x" outside of one is just text.
/// Only a line feed ends a line: any other separator belongs to the content of the file.
/// </summary>
internal ref struct DiffScanner(ReadOnlySpan<char> text)
{
    private ReadOnlySpan<char> _rest = text;
    private bool _done = text.IsEmpty;
    private int _oldLeft, _newLeft, _nextOld, _nextNew;
    private bool _gitHeader, _plusExpected, _afterHunkLine;

    public ReadOnlySpan<char> Line { get; private set; }
    public DiffLineKind Kind { get; private set; }
    /// <summary>Line numbers of the current line in the old and the new file.</summary>
    public int Old { get; private set; }
    public int New { get; private set; }
    /// <summary>The file the current line belongs to (the new name of a renamed one); null before the first file header.</summary>
    public string? Path { get; private set; }
    /// <summary>The current line is the first one of a file's diff.</summary>
    public bool StartsFile { get; private set; }

    /// <summary>Number of lines not read yet. They are counted, not looked at.</summary>
    public readonly int Remaining => _done ? 0 : _rest.Count('\n') + 1;

    public bool MoveNext()
    {
        if (_done) return false;
        var end = _rest.IndexOf('\n');
        var line = end < 0 ? _rest : _rest[..end];
        if (end < 0) _done = true; else _rest = _rest[(end + 1)..];
        Line = line.EndsWith('\r') ? line[..^1] : line;
        StartsFile = false;
        Kind = Classify();
        _afterHunkLine = Kind is DiffLineKind.Added or DiffLineKind.Removed or DiffLineKind.Context;
        return true;
    }

    private DiffLineKind Classify()
    {
        if (_afterHunkLine && Line.StartsWith('\\')) return DiffLineKind.NoNewline;
        if (_oldLeft > 0 || _newLeft > 0)
        {
            // An empty line is a context line whose only space was stripped.
            var sign = Line.IsEmpty ? ' ' : Line[0];
            (Old, New) = (_nextOld, _nextNew);
            if (sign == '+' && _newLeft > 0) { _newLeft--; _nextNew++; return DiffLineKind.Added; }
            if (sign == '-' && _oldLeft > 0) { _oldLeft--; _nextOld++; return DiffLineKind.Removed; }
            if (sign == ' ' && _oldLeft > 0 && _newLeft > 0) { _oldLeft--; _newLeft--; _nextOld++; _nextNew++; return DiffLineKind.Context; }
            _oldLeft = _newLeft = 0;   // the diff was cut in the middle of the hunk
        }
        if (_plusExpected)
        {
            _plusExpected = _gitHeader = false;
            SetPath(Line[4..], "b/");
            return DiffLineKind.Header;
        }
        if (Line.StartsWith("diff --git ", StringComparison.Ordinal))
        {
            var name = Line.LastIndexOf(" b/", StringComparison.Ordinal);
            Path = (name >= 0 ? Line[(name + 3)..] : Line["diff --git ".Length..]).ToString();
            StartsFile = _gitHeader = true;
            return DiffLineKind.Header;
        }
        if (Line.StartsWith("--- ", StringComparison.Ordinal) && !_done && _rest.StartsWith("+++ ", StringComparison.Ordinal))
        {
            _plusExpected = true;
            StartsFile = !_gitHeader;
            SetPath(Line[4..], "a/");
            return DiffLineKind.Header;
        }
        if (Line.StartsWith("@@ -", StringComparison.Ordinal) && ReadHunkHeader(Line[4..])) { _gitHeader = false; return DiffLineKind.Hunk; }
        if (_gitHeader && IsMeta(Line)) return DiffLineKind.Meta;
        _gitHeader = false;
        return DiffLineKind.Text;
    }

    private void SetPath(ReadOnlySpan<char> name, string prefix)
    {
        name = name.TrimEnd('\t');   // git ends a name that contains spaces with a tab
        if (name is "/dev/null") return;
        Path = (name.StartsWith(prefix, StringComparison.Ordinal) ? name[prefix.Length..] : name).ToString();
    }

    private static bool IsMeta(ReadOnlySpan<char> line)
    {
        foreach (var start in (ReadOnlySpan<string>)["index ", "old mode ", "new mode ", "new file mode ", "deleted file mode ", "similarity index ", "dissimilarity index ",
                     "rename from ", "rename to ", "copy from ", "copy to ", "Binary files "])
            if (line.StartsWith(start, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>"12,3 +14,5 @@ ..."; a count that is left out is 1.</summary>
    private bool ReadHunkHeader(ReadOnlySpan<char> s)
    {
        if (!Range(ref s, out var oldStart, out var oldCount) || !s.StartsWith(" +", StringComparison.Ordinal)) return false;
        s = s[2..];
        if (!Range(ref s, out var newStart, out var newCount) || !s.StartsWith(" @@", StringComparison.Ordinal)) return false;
        (_nextOld, _nextNew, _oldLeft, _newLeft) = (oldStart, newStart, oldCount, newCount);
        return true;

        static bool Range(ref ReadOnlySpan<char> s, out int start, out int count)
        {
            count = 1;
            if (!Number(ref s, out start)) return false;
            if (!s.StartsWith(',')) return true;
            s = s[1..];
            return Number(ref s, out count);
        }

        static bool Number(ref ReadOnlySpan<char> s, out int value)
        {
            var digits = s.IndexOfAnyExceptInRange('0', '9');
            if (digits < 0) digits = s.Length;
            var ok = int.TryParse(s[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out value);
            s = s[digits..];
            return ok;
        }
    }
}

/// <summary>Changed lines of a text that contains unified diffs, in total and per file (the same file in several diffs is summed).</summary>
internal sealed record DiffSummary(int Added, int Removed, IReadOnlyList<DiffStatEntry> Files)
{
    public static DiffSummary Of(ReadOnlySpan<char> text)
    {
        var files = new List<DiffStatEntry>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        int added = 0, removed = 0, fileAdded = 0, fileRemoved = 0;
        string? path = null;
        void Close()
        {
            if (path is not null)
            {
                if (!index.TryGetValue(path, out var i)) { i = index[path] = files.Count; files.Add(new DiffStatEntry(path, 0, 0)); }
                files[i] = files[i] with { Added = files[i].Added + fileAdded, Removed = files[i].Removed + fileRemoved };
            }
            added += fileAdded;
            removed += fileRemoved;
            fileAdded = fileRemoved = 0;
        }
        var scan = new DiffScanner(text);
        while (scan.MoveNext())
        {
            if (scan.StartsFile) Close();
            path = scan.Path;   // a later header line may still replace the name (a rename, a deleted file)
            if (scan.Kind == DiffLineKind.Added) fileAdded++;
            else if (scan.Kind == DiffLineKind.Removed) fileRemoved++;
        }
        Close();
        return new DiffSummary(added, removed, files);
    }
}
