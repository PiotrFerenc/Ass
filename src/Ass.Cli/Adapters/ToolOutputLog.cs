namespace Ass.Cli.Adapters;

/// <summary>One finished call: its line on screen and the full result, both ready to print.</summary>
public sealed record ToolOutputEntry(string Call, bool Failed, string Text);

/// <summary>The results of the last tool calls, for /output. In memory only and bounded, both in number and in size.</summary>
public sealed class ToolOutputLog
{
    internal const int MaxEntries = 50, MaxChars = 1_000_000;
    private readonly object _lock = new();
    private readonly LinkedList<ToolOutputEntry> _entries = [];   // newest first
    private long _chars;

    public int Count { get { lock (_lock) return _entries.Count; } }

    public void Add(ToolOutputEntry entry)
    {
        lock (_lock)
        {
            _entries.AddFirst(entry);
            _chars += entry.Text.Length;
            // The newest result is kept whatever its size: it is the one the user has just seen fail.
            while (_entries.Count > 1 && (_entries.Count > MaxEntries || _chars > MaxChars))
            {
                _chars -= _entries.Last!.Value.Text.Length;
                _entries.RemoveLast();
            }
        }
    }

    /// <summary>The <paramref name="back"/>-th last result, 1 being the last one; null when there is none.</summary>
    public ToolOutputEntry? Get(int back)
    {
        lock (_lock) return back < 1 ? null : _entries.ElementAtOrDefault(back - 1);
    }
}
