using Ass.Agent.Runtime;
using Ass.Cli.Ui;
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
    bool? animate = null)   // null = animate only on an interactive ANSI terminal; tests force it
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, (DateTimeOffset Start, string? Summary)> _calls = new();
    private StreamingRenderer _stream = new(console, theme);
    private readonly bool _animate = animate ?? (!Console.IsOutputRedirected
        && console.Profile.Capabilities is { Ansi: true, Interactive: true });
    private Timer? _spinner;
    private bool _spinCurrent;
    private long _spinVersion;
    private int _spinFrame;
    private string? _spinCallId;
    private ToolCallStatus? _spinStatus;
    private bool _spinThinking;                 // the spinner line is "Thinking…" (waiting for the model), not a running tool
    private DateTimeOffset _thinkingStart;

    /// <summary>Last error seen in the stream (null when the turn ended cleanly).</summary>
    public string? LastError { get; private set; }

    /// <summary>Starts a turn and shows the "Thinking…" animation until the model produces its first event.</summary>
    public void BeginTurn()
    {
        using var _ = gate.Enter();
        if (_spinCurrent) StopSpinner(clear: true);
        _stream = new StreamingRenderer(console, theme);
        _calls.Clear();
        LastError = null;
        StartThinking();
    }

    /// <summary>Stops any running animation (turn finished, cancelled or failed) so no spinner line is left behind.</summary>
    public void EndTurn()
    {
        using var _ = gate.Enter();
        if (_spinCurrent) StopSpinner(clear: true);
    }

    /// <summary>Caller holds the gate.</summary>
    private void StartThinking()
    {
        if (!_animate) return;
        _spinThinking = true;
        _thinkingStart = _time.GetUtcNow();
        _spinFrame = 0;
        _stream.RenderThinking(0, TimeSpan.Zero);
        _spinVersion = gate.Version;
        _spinCurrent = true;
        _spinner = new Timer(_ => Tick(), null, 100, 100);
    }

    private void StopSpinner(bool clear)
    {
        _spinner?.Dispose();
        _spinner = null;
        // the spinner line is only ours to touch if nobody else wrote since its last frame (+1 = this Enter)
        if (_spinCurrent && gate.Version == _spinVersion + 1)
        {
            if (_spinThinking || clear) _stream.ClearLine();   // a "Thinking…" line never stays on screen
            else if (_spinStatus is { } st) { _stream.RenderToolRunning(st, null); console.WriteLine(); }
        }
        _spinCurrent = false;
        _spinThinking = false;
        _spinCallId = null;
    }

    private void Tick()
    {
        using var entered = gate.TryEnter();
        if (entered is null || !_spinCurrent) return;
        if (gate.Version != _spinVersion + 1) { _spinCurrent = false; return; } // someone else wrote: leave the line alone
        if (_spinThinking) _stream.RenderThinking(++_spinFrame, _time.GetUtcNow() - _thinkingStart);
        else if (_spinStatus is { } st) _stream.RenderToolRunning(st, ++_spinFrame);
        else return;
        _spinVersion = gate.Version;
    }

    public void Render(AgentEvent ev)
    {
        using var _ = gate.Enter();
        if (_spinCurrent && !(ev is ToolCallCompleted done0 && done0.CallId == _spinCallId))
            StopSpinner(clear: false);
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
                _spinStatus = status;
                _spinCallId = s.CallId;
                _spinFrame = 0;
                _stream.RenderToolRunning(status, 0);
                _spinVersion = gate.Version;
                _spinCurrent = true;
                _spinner = new Timer(_ => Tick(), null, 100, 100);
                break;
            }
            case ToolCallCompleted c:
            {
                if (_spinCurrent && c.CallId == _spinCallId) StopSpinner(clear: true);
                _stream.Complete();
                _calls.Remove(c.CallId, out var call);
                TimeSpan? dur = call.Start == default ? null : _time.GetUtcNow() - call.Start;
                var failed = c.IsError || (c.Result?.StartsWith("ERROR", StringComparison.Ordinal) ?? false);
                _stream.RenderToolCall(new ToolCallStatus(c.ToolName, call.Summary,
                    failed ? ToolCallState.Failed : ToolCallState.Completed, dur, failed ? c.Result : null));
                if (invalidator.OnToolCompleted(c.CallId, c.ToolName))
                    Dim("  workspace will be reloaded on next use");
                if (_calls.Count == 0) StartThinking();   // the model now reads the tool result: waiting again
                break;
            }
            case TodoUpdated td:
            {
                _stream.Complete();
                var items = td.Items.Select(i => new TodoItem(i.Title, i.IsComplete ? TodoStatus.Done : TodoStatus.Pending)).ToList();
                state.TodosChanged(items);
                _stream.RenderTodos(items);
                break;
            }
            case ModeChanged m:
                _stream.Complete();
                if (Enum.TryParse<AgentMode>(m.Mode, ignoreCase: true, out var mode) && Enum.IsDefined(mode))
                {
                    state.ModeChanged(mode);
                    _stream.RenderMode(mode);
                }
                break;
            case ApprovalResolved r when r.Decision == AgentDecision.Reject:
                { console.Write(new Text($"{theme.Cross} ", theme.Error)); Dim($"{r.ToolName} rejected"); }
                break;
            case TurnError e:
                _stream.Complete();
                LastError = e.Error.Message;
                console.Write(new Text($"{theme.Cross} {e.Error.Message}", theme.Error));
                console.WriteLine();
                break;
            case TurnCompleted done:
                _stream.Complete();
                if (done.InputTokens is not null || done.OutputTokens is not null) usage?.Add(done.InputTokens, done.OutputTokens);
                if (done.Cancelled) Dim("Turn cancelled.");
                else if (done.InputTokens is not null || done.OutputTokens is not null)
                    Dim($"{done.InputTokens ?? 0} in · {done.OutputTokens ?? 0} out tokens", rightAlign: true);
                break;
        }
    }

    private void Dim(string text, bool rightAlign = false)
    {
        if (rightAlign) text = text.PadLeft(Math.Max(text.Length, console.Profile.Width - 1));
        console.Write(new Text(text, theme.Dim));
        console.WriteLine();
    }
}
