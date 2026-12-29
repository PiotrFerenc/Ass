using System.Text;

namespace Ass.Cli.Ui;

/// <summary>
/// The entries typed so far, oldest first, and the file they are kept in: one entry per line, with backslash, CR and LF escaped. The first
/// line of the file names the format; a file without it was written by an older version, which escaped the line feed only, so there a
/// typed "\n" cannot be told from a line break. Such a file is still read and is converted by the first save.
/// </summary>
public sealed class InputHistory
{
    private const string Header = "#ass-history-2";

    /// <summary>Longer entries (large pastes) stay in memory only: the file is read at every start.</summary>
    internal const int MaxStoredLength = 100_000;

    private readonly List<string> _items = [];
    private readonly List<string> _unsaved = [];
    private readonly int _max;
    private int _lines;   // entries believed to be in the file; another instance may have added more, so it only decides when to trim

    public InputHistory(int max = 500) => _max = max;

    public IReadOnlyList<string> Items => _items;

    public void Add(string entry)
    {
        if (Append(entry) && entry.Length <= MaxStoredLength) _unsaved.Add(entry);
    }

    private bool Append(string entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return false;
        if (_items.Count > 0 && _items[^1] == entry) return false;
        _items.Add(entry);
        if (_items.Count > _max) _items.RemoveAt(0);
        return true;
    }

    public void Load(string path)
    {
        if (!File.Exists(path)) return;
        var entries = Read(path);
        _lines = entries.Count;
        foreach (var e in entries) Append(e);
    }

    /// <summary>
    /// Adds the entries that are not in the file yet. Normally they are appended, so what another running instance saved meanwhile stays,
    /// and a crash can cost at most the entry being written. An old-format or overgrown file is rewritten through a temporary file.
    /// Instances exclude each other with a lock file beside the history (the history itself is replaced, so it cannot carry the lock).
    /// Entries that could not be written are tried again by the next call.
    /// </summary>
    public void Save(string path)
    {
        if (_unsaved.Count == 0) return;
        path = Path.GetFullPath(path);
        if (Directory.Exists(path)) throw new IOException($"The history path is a directory: {path}");
        if (File.Exists(path) && File.ResolveLinkTarget(path, returnFinalTarget: true) is { } target) path = target.FullName;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var _ = Lock(path + ".lock");
        if (_lines + _unsaved.Count <= _max + 100 && IsCurrentFormat(path))
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            var text = new StringBuilder();
            file.Seek(-1, SeekOrigin.End);
            if (file.ReadByte() != '\n') text.Append('\n');   // a line cut short by a crash must not swallow the next one
            foreach (var e in _unsaved) text.Append(Escape(e)).Append('\n');
            file.Write(Encoding.UTF8.GetBytes(text.ToString()));
            _lines += _unsaved.Count;
        }
        else
        {
            List<string> entries = [.. File.Exists(path) ? Read(path) : [], .. _unsaved];
            if (entries.Count > _max) entries.RemoveRange(0, entries.Count - _max);
            var temp = path + ".tmp";
            File.WriteAllText(temp, string.Concat(entries.Select(Escape).Prepend(Header).Select(l => l + "\n")));
            if (!OperatingSystem.IsWindows() && File.Exists(path)) File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            File.Move(temp, path, overwrite: true);
            _lines = entries.Count;
        }
        _unsaved.Clear();
    }

    /// <summary>Another instance holds the lock for milliseconds only, so a short wait is enough; after that the save fails and is repeated later.</summary>
    private static FileStream Lock(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 20) { Thread.Sleep(20); }
        }
    }

    private static bool IsCurrentFormat(string path)
    {
        if (!File.Exists(path)) return false;
        using var reader = new StreamReader(path);
        return reader.ReadLine() == Header;
    }

    private static List<string> Read(string path)
    {
        var lines = File.ReadAllLines(path);
        return lines is [Header, ..]
            ? lines.Skip(1).Where(l => l.Length > 0).Select(Unescape).ToList()
            : lines.Where(l => l.Length > 0).Select(l => l.Replace("\\n", "\n")).ToList();
    }

    private static string Escape(string entry) => entry.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n");

    private static string Unescape(string line)
    {
        if (!line.Contains('\\')) return line;
        var sb = new StringBuilder(line.Length);
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] != '\\' || i + 1 == line.Length) { sb.Append(line[i]); continue; }
            sb.Append(line[++i] switch { 'n' => '\n', 'r' => '\r', var c => c });
        }
        return sb.ToString();
    }
}
