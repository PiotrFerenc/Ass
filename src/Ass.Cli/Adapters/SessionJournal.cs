using System.Text;
using Ass.Agent.Runtime;

namespace Ass.Cli.Adapters;

/// <summary>
/// Compact, bounded record of what happened in the current session (user requests, tool calls with their outcome, rejected approvals,
/// undo, errors). It is the raw material of /learn: hard signals the model cannot make up, unlike its own account of events.
/// Not persisted; a session restored with /resume starts with an empty journal.
/// </summary>
public sealed class SessionJournal
{
    internal const int MaxChars = 60_000;
    private readonly object _lock = new();
    private readonly List<string> _lines = [];
    private readonly Dictionary<string, (string Name, string Args)> _calls = [];
    private readonly StringBuilder _assistant = new();
    private readonly List<string> _recalled = [];
    private int _chars, _users, _rejected, _undone, _errors, _buildOrTestFailures, _signalsSeen;

    public bool HasContent { get { lock (_lock) return _users > 0; } }

    /// <summary>Ids of the lessons handed to the agent in this session.</summary>
    public IReadOnlyList<string> RecalledLessonIds { get { lock (_lock) return _recalled.ToList(); } }

    private int Signals => _errors + _buildOrTestFailures + _rejected + _undone;

    /// <summary>Called when /learn has looked at the session: the signals so far no longer trigger the hint.</summary>
    public void MarkLearned() { lock (_lock) { _signalsSeen = Signals; _lastUndoCount = _undone; } }

    /// <summary>
    /// One-line suggestion to run /learn, returned once after at least two new failures/rejections (or any new undo) since the last hint or
    /// /learn; null otherwise. Nothing is written by it.
    /// </summary>
    public string? TakeLearnHint()
    {
        lock (_lock)
        {
            var fresh = Signals - _signalsSeen;
            if (fresh < 2 && !(_undone > 0 && fresh >= 1 && _lastUndoCount < _undone)) { return null; }
            _signalsSeen = Signals;
            _lastUndoCount = _undone;
            return $"this session had {fresh} failed or rejected step(s); /learn can turn them into lessons for the next plan";
        }
    }

    private int _lastUndoCount;

    public void Reset()
    {
        lock (_lock)
        {
            _lines.Clear(); _calls.Clear(); _assistant.Clear();
            _recalled.Clear();
            _chars = _users = _rejected = _undone = _errors = _buildOrTestFailures = _signalsSeen = _lastUndoCount = 0;
        }
    }

    public void RecordUser(string text)
    {
        lock (_lock)
        {
            FlushAssistant();
            _users++;
            Add($"USER{(_users > 1 ? " (follow-up, may correct the agent)" : "")}: {OneLine(text, 700)}");
        }
    }

    public void RecordUndo(bool restored)
    {
        lock (_lock)
        {
            FlushAssistant();
            if (restored) _undone++;
            Add(restored ? "USER ran /undo: the working tree was restored to the last checkpoint (the agent's changes were thrown away)" : "USER tried /undo (not applied)");
        }
    }

    public void Record(AgentEvent ev)
    {
        lock (_lock)
        {
            switch (ev)
            {
                case TextDelta t:
                    if (_assistant.Length < 4000) _assistant.Append(t.Text);
                    return;
                case ToolCallStarted s:
                    FlushAssistant();
                    _calls[s.CallId] = (s.ToolName, Brief(s.Arguments));
                    return;
                case ToolCallCompleted c:
                {
                    FlushAssistant();
                    _calls.Remove(c.CallId, out var call);
                    var name = call.Name ?? c.ToolName;
                    var failed = c.IsError || (c.Result?.StartsWith("ERROR", StringComparison.Ordinal) ?? false);
                    var result = OneLine(c.Result, failed || name is "build_project" or "run_tests" ? 300 : 80);
                    if (failed) _errors++;
                    if (!failed && name is "build_project" or "run_tests" && IsFailingRun(c.Result)) _buildOrTestFailures++;
                    Add($"TOOL {name}({call.Args}) -> {(failed ? "ERROR " : "")}{result}");
                    return;
                }
                case ApprovalResolved r when r.Decision == ApprovalDecision.Reject:
                    FlushAssistant();
                    _rejected++;
                    Add($"USER REJECTED the call to {r.ToolName} (the agent proposed something the user did not want){(r.Comment is null ? "" : $"; the user wrote: {OneLine(r.Comment, 300)}")}");
                    return;
                case LessonsRecalled lr:
                    foreach (var id in lr.Ids ?? []) if (!_recalled.Contains(id)) _recalled.Add(id);
                    Add($"LESSONS recalled before planning: {string.Join("; ", lr.Titles)}");
                    return;
                case ModeChanged m:
                    FlushAssistant();
                    Add($"MODE -> {m.Mode}");
                    return;
                case TurnError e:
                    FlushAssistant();
                    Add($"TURN ERROR: {OneLine(e.Error.Message, 200)}");
                    return;
                case TurnCompleted:
                    FlushAssistant();
                    return;
            }
        }
    }

    /// <summary>The journal as text for the reflection prompt: a summary of the hard signals, then the newest events that fit.</summary>
    public string Render(int maxChars = 24_000)
    {
        lock (_lock)
        {
            FlushAssistant();
            var sb = new StringBuilder();
            sb.Append($"Signals: {_users} user message(s), {_errors} failed tool call(s), {_buildOrTestFailures} failing build/test run(s), {_rejected} rejected approval(s), {_undone} undo(s).\n\n");
            var budget = Math.Max(1000, maxChars - sb.Length);
            var take = new List<string>();
            var used = 0;
            for (var i = _lines.Count - 1; i >= 0; i--)
            {
                if (used + _lines[i].Length + 1 > budget) { take.Add("[... earlier events omitted ...]"); break; }
                take.Add(_lines[i]); used += _lines[i].Length + 1;
            }
            take.Reverse();
            return sb.Append(string.Join('\n', take)).ToString();
        }
    }

    private void FlushAssistant()
    {
        if (_assistant.Length == 0) return;
        var text = OneLine(_assistant.ToString());
        _assistant.Clear();
        if (text.Length == 0) return;
        Add("ASSISTANT: " + (text.Length <= 500 ? text : text[..250] + " […] " + text[^240..]));
    }

    private void Add(string line)
    {
        _lines.Add(line);
        _chars += line.Length + 1;
        while (_chars > MaxChars && _lines.Count > 1) { _chars -= _lines[0].Length + 1; _lines.RemoveAt(0); }
    }

    /// <summary>A build/test result that is neither a success line nor "all passed".</summary>
    internal static bool IsFailingRun(string? result) =>
        result is not null && !result.Contains("succeeded", StringComparison.OrdinalIgnoreCase) && !result.Contains("tests passed", StringComparison.OrdinalIgnoreCase);

    private static string Brief(IReadOnlyDictionary<string, object?>? args)
    {
        if (args is null || args.Count == 0) return "";
        var parts = new List<string>();
        foreach (var (k, v) in args)
        {
            var s = v?.ToString() ?? "";
            if (k is "content" or "new_text" or "old_text" or "text" or "source" or "new_source") parts.Add($"{k}=<{s.Length} chars>");
            else parts.Add($"{k}={OneLine(s, 70)}");
        }
        return string.Join(", ", parts);
    }

    private static string OneLine(string? s) => string.Join(' ', (s ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>
    /// <see cref="OneLine(string?)"/> cut to <paramref name="max"/> characters, without joining the whole text first: a tool result can
    /// be thousands of characters long and only its start is kept.
    /// </summary>
    internal static string OneLine(string? s, int max)
    {
        var text = s.AsSpan();
        var sb = new StringBuilder(Math.Min(text.Length, max + 1));
        while (!text.IsEmpty && sb.Length <= max)
        {
            var end = text.IndexOfAny('\r', '\n');
            var line = (end < 0 ? text : text[..end]).Trim();
            text = end < 0 ? [] : text[(end + 1)..];
            if (line.IsEmpty) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(line);
        }
        return sb.Length <= max ? sb.ToString() : sb.ToString(0, max - 1) + "…";
    }
}
