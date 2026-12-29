using Ass.Agent.Runtime;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Spectre.Console;
using AgentDecision = Ass.Agent.Runtime.ApprovalDecision;

namespace Ass.Cli.Adapters;

/// <summary>Maps the agent event stream to console output (FR-U1, FR-U3).</summary>
public sealed class AgentEventRenderer(
    IAnsiConsole console,
    Theme theme,
    ConsoleGate gate,
    ISessionStateSink state,
    WorkspaceInvalidator invalidator,
    TimeProvider? time = null,
    SessionUsage? usage = null,
    bool? animate = null,
    StatusBar? statusBar = null,
    ISessionControl? session = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, (DateTimeOffset Start, string? Summary)> _calls = new();
    private StreamingRenderer _stream = new(console, theme);
    private readonly bool _animate = animate ?? (!Console.IsOutputRedirected
        && console.Profile.Capabilities is { Ansi: true, Interactive: true });
    private sealed record Group(string Name, int Count, int Rows);
    private Group? _group;
    private AgentMode? _lastMode;
    private IReadOnlyList<TodoItem>? _lastTodos;
    private Timer? _spinner;
    private bool _spinCurrent;
    private long _spinVersion;
    private int _spinFrame;
    private readonly List<(string CallId, ToolCallStatus Status)> _running = [];   // started, not completed (animated mode only)
    private SubAgentActivity? _activity;   // newest step of a sub-agent behind one of the running calls
    private DateTimeOffset? _thinkingSince;   // set while the animated line is "Thinking…": nothing runs, the model has not answered yet

    /// <summary>Last error seen in the stream (null when the turn ended cleanly).</summary>
    public string? LastError { get; private set; }

    /// <summary>Starts a turn and shows "Thinking…" until the first visible event.</summary>
    public void BeginTurn()
    {
        using var _ = gate.Enter();
        gate.BeforePrompt = MakeRoomForPrompt;
        ClearSpinner();
        _stream = new StreamingRenderer(console, theme);
        _calls.Clear();
        _running.Clear();
        _activity = null;
        _group = null;
        LastError = null;
        _thinkingSince = null;
        ShowSpinner();
    }

    /// <summary>The turn is over, however it ended: no animated line is left behind.</summary>
    public void EndTurn()
    {
        using var _ = gate.Enter();
        gate.BeforePrompt = null;
        ClearSpinner();
        _thinkingSince = null;
        LeaveUnfinished();
    }

    /// <summary>A prompt is about to write (the gate is held by it): leave the cursor at the start of an empty line.</summary>
    private void MakeRoomForPrompt()
    {
        ClearSpinner();
        _thinkingSince = null;
        _group = null;   // the prompt's rows end up below the group: it can no longer be rewound
        _stream.Complete();
    }

    /// <summary>True while the cursor is still on the spinner line, i.e. nobody else wrote since its last frame (+1 = this Enter).</summary>
    private bool OwnsSpinnerLine => _spinCurrent && gate.Version == _spinVersion + 1;

    /// <summary>Stops the animation and erases its line. False when there was no line of ours to erase.</summary>
    private bool ClearSpinner()
    {
        var owned = OwnsSpinnerLine;
        _spinner?.Dispose();
        _spinner = null;
        if (owned) _stream.ClearLine();
        _spinCurrent = false;
        return owned;
    }

    /// <summary>Draws the one animated line: every call still running or, when there is none, that the model is thinking.</summary>
    private void ShowSpinner()
    {
        if (!_animate) return;
        if (_running.Count > 0) _thinkingSince = null;
        else if (_thinkingSince is null) { _thinkingSince = _time.GetUtcNow(); _spinFrame = 0; }
        _stream.Complete();   // never draw over a line of text that is still open
        DrawSpinner();
        _spinVersion = gate.Version;
        _spinCurrent = true;
        _spinner ??= new Timer(_ => Tick(), null, 100, 100);
    }

    private void DrawSpinner()
    {
        if (_thinkingSince is { } since) _stream.RenderThinking(_spinFrame, _time.GetUtcNow() - since);
        else _stream.RenderToolRunning(RunningStatus(), _spinFrame);
    }

    /// <summary>
    /// One call: the call itself. Several: names with counts, e.g. "read_file ×3, grep". While a sub-agent works, its current step
    /// follows the names: "delegate › grep(pattern=x)".
    /// </summary>
    private ToolCallStatus RunningStatus()
    {
        if (_running.Count == 1 && _activity is null) return _running[0].Status;
        var names = _running.GroupBy(r => r.Status.ToolName)
            .Select(g => g.Count() == 1 ? g.Key : $"{g.Key} {(theme.Unicode ? "×" : "x")}{g.Count()}");
        var label = string.Join(", ", names);
        return _activity is { } step
            ? new ToolCallStatus($"{label} {(theme.Unicode ? "›" : ">")} {step.ToolName}", ToolArguments.Summarize(step.Arguments), ToolCallState.Started)
            : new ToolCallStatus(label, null, ToolCallState.Started);
    }

    /// <summary>The turn ended under these calls (cancelled or failed): leave one static line for each.</summary>
    private void LeaveUnfinished()
    {
        foreach (var (_, status) in _running) _stream.RenderToolCall(status);
        _running.Clear();
        _activity = null;
    }

    private void Tick()
    {
        using var entered = gate.TryEnter();
        if (entered is null || !_spinCurrent) return;
        if (!OwnsSpinnerLine) { _spinCurrent = false; return; } // someone else wrote: leave the line alone
        _spinFrame++;
        DrawSpinner();
        _spinVersion = gate.Version;
    }

    public void Render(AgentEvent ev)
    {
        using var _ = gate.Enter();
        if (ev is TextDelta blank && string.IsNullOrWhiteSpace(blank.Text))
        {
            // Models send bare newlines around tool calls: nothing visible, so neither the spinner nor the group is interrupted.
            var owned = OwnsSpinnerLine;
            _stream.Append(blank.Text);
            if (owned) _spinVersion = gate.Version;
            return;
        }
        var cleanSlot = ClearSpinner();
        if ((_running.Count > 0 || _thinkingSince is not null) && !cleanSlot) _group = null; // something else was written since: rows can no longer be rewound reliably
        if (ev is TurnError or TurnCompleted) { _stream.Complete(); LeaveUnfinished(); }
        if (ev is not (ToolCallStarted or ToolCallCompleted or SubAgentActivity)) _group = null;
        switch (ev)
        {
            case TextDelta t:
                _stream.Append(t.Text);
                break;
            case ToolCallStarted s:
            {
                _stream.Complete();
                var summary = ToolArguments.Summarize(s.Arguments);
                _calls[s.CallId] = (_time.GetUtcNow(), summary);
                invalidator.OnToolStarted(s.CallId, s.Arguments);
                var status = new ToolCallStatus(s.ToolName, summary, ToolCallState.Started);
                if (!_animate) { _stream.RenderToolCall(status); break; }
                if (_running.Count == 0) _spinFrame = 0;
                _running.Add((s.CallId, status));
                break;
            }
            case ToolCallCompleted c:
            {
                _stream.Complete();
                _running.RemoveAll(r => r.CallId == c.CallId);
                if (_activity?.ParentCallId == c.CallId) _activity = null;
                _calls.Remove(c.CallId, out var call);
                TimeSpan? dur = call.Start == default ? null : _time.GetUtcNow() - call.Start;
                var failed = c.IsError || (c.Result?.StartsWith("ERROR", StringComparison.Ordinal) ?? false);
                var status = new ToolCallStatus(c.ToolName, call.Summary,
                    failed ? ToolCallState.Failed : ToolCallState.Completed, dur, failed ? c.Result : null);
                RenderCompleted(status, cleanSlot);
                if (invalidator.OnToolCompleted(c.CallId, c.ToolName))
                {
                    Dim("    workspace is being rechecked against the disk");
                    _group = null;
                }
                break;
            }
            case SubAgentActivity a:
                if (_running.Any(r => r.CallId == a.ParentCallId)) _activity = a;   // shown by the running line only; nothing is logged
                break;
            case TodoUpdated td:
            {
                _stream.Complete();
                var items = td.Items.Select(i => new TodoItem(i.Title, i.IsComplete ? TodoStatus.Done : TodoStatus.Pending)).ToList();
                state.TodosChanged(items);
                RenderTodoUpdate(items);
                break;
            }
            case ModeChanged m:
                _stream.Complete();
                if (Enum.TryParse<AgentMode>(m.Mode, ignoreCase: true, out var mode) && Enum.IsDefined(mode))
                {
                    var known = session?.Mode ?? _lastMode; // read before the sink updates it
                    state.ModeChanged(mode);
                    _lastMode = mode;
                    if (known != mode) _stream.RenderMode(mode);
                }
                break;
            case LessonsRecalled lr:
                _stream.Complete();
                Dim($"{theme.Bullet} recalled {lr.Titles.Count} lesson(s): {string.Join("; ", lr.Titles)}");
                break;
            case HistoryPruned hp:
                // Otherwise invisible: the agent re-reading a file it "already read" is explained by this line.
                _stream.Complete();
                Dim($"{theme.Bullet} trimmed {hp.Results} old tool result(s) from the history" +
                    (hp.Characters > 0 ? $": about {SessionUsage.Compact(hp.Characters)} characters freed" : ""));
                break;
            case ApprovalResolved r when r.Decision == AgentDecision.Reject:
                { console.Write(new Text($"{new string(' ', StreamingRenderer.ToolIndent)}{theme.Cross} ", theme.Error)); Dim($"{r.ToolName} rejected"); }
                break;
            case VerificationRequested:
                _stream.Complete();
                Dim("  edits not verified: asking the agent to build/test before finishing");
                break;
            case TurnError e:
                _stream.Complete();
                LastError = e.Error.Message;
                console.Write(new Text($"{theme.Cross} {e.Error.Message}", theme.Error));
                console.WriteLine();
                break;
            case TurnCompleted done:
                _stream.Complete();
                if (done.InputTokens is not null || done.OutputTokens is not null) usage?.Add(done.InputTokens, done.OutputTokens, done.LastInputTokens, done.SubAgentTokens, done.CachedInputTokens, done.ModelCalls);
                if (done.Cancelled) Dim("Turn cancelled.");
                else if ((done.InputTokens ?? 0) + (done.OutputTokens ?? 0) > 0 && statusBar is not { IsEnabled: true })
                    Dim($"{done.InputTokens ?? 0} in{(done.CachedInputTokens is > 0 ? $" ({done.CachedInputTokens} cached)" : "")} · {done.OutputTokens ?? 0} out tokens", rightAlign: true);
                break;
        }
        // No spinner after text (the cursor is in the middle of a line), before an approval prompt or after the end. An approved call
        // is running even when its start has not been reported: that is not thinking.
        if (ev is TextDelta or ApprovalRequested or TurnError or TurnCompleted
            || (_running.Count == 0 && ev is ApprovalResolved { Decision: not AgentDecision.Reject })) _thinkingSince = null;
        else ShowSpinner();
    }

    private void RenderCompleted(ToolCallStatus status, bool cleanSlot)
    {
        if (status.State != ToolCallState.Completed || !_animate || !cleanSlot)
        {
            _group = null;
            _stream.RenderToolCall(status);
            return;
        }
        var fits = _stream.CompletedLineWidth(status) < console.Profile.Width;
        if (_group is { } g && g.Name == status.ToolName)
        {
            var count = g.Count + 1;
            if (count >= 3)
            {
                _stream.RewindLines(g.Rows);
                _stream.RenderToolGroup(status.ToolName, count);
                _group = g with { Count = count, Rows = 1 };
                return;
            }
            _stream.RenderToolCall(status);
            _group = fits ? g with { Count = count, Rows = g.Rows + 1 } : null;
            return;
        }
        _stream.RenderToolCall(status);
        _group = fits ? new Group(status.ToolName, 1, 1) : null;
    }

    private void RenderTodoUpdate(IReadOnlyList<TodoItem> items)
    {
        var prev = _lastTodos;
        _lastTodos = items;
        var done = items.Count(t => t.Status == TodoStatus.Done);
        if (prev is not null && prev.Count == items.Count && items.Count > 0 && prev.Zip(items).All(p => p.First.Text == p.Second.Text))
        {
            var changed = items.Where((t, i) => t.Status != prev[i].Status).ToList();
            if (changed.Count == 0) return;
            if (changed.Count == 1) { _stream.RenderTodoChange(changed[0], done, items.Count); return; }
        }
        _stream.RenderTodos(items);
    }

    private void Dim(string text, bool rightAlign = false)
    {
        if (rightAlign) text = text.PadLeft(Math.Max(text.Length, console.Profile.Width - 1));
        console.Write(new Text(text, theme.Dim));
        console.WriteLine();
    }
}
