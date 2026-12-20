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
    SessionUsage? usage = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, (DateTimeOffset Start, string? Summary)> _calls = new();
    private StreamingRenderer _stream = new(console, theme);
    private readonly bool _animate = !Console.IsOutputRedirected
        && console.Profile.Capabilities is { Ansi: true, Interactive: true };
    private Timer? _spinner;
    private bool _spinCurrent;
    private long _spinVersion;
    private int _spinFrame;
    private string? _spinCallId;
    private ToolCallStatus? _spinStatus;

    /// <summary>Last error seen in the stream (null when the turn ended cleanly).</summary>
    public string? LastError { get; private set; }

    public void BeginTurn()
    {
        _stream = new StreamingRenderer(console, theme);
        _calls.Clear();
        LastError = null;
    }

    private void StopSpinner(bool clear)
    {
        _spinner?.Dispose();
        _spinner = null;
        // the spinner line is only ours to touch if nobody else wrote since its last frame (+1 = this Enter)
        if (_spinCurrent && gate.Version == _spinVersion + 1 && _spinStatus is { } st)
        {
            if (clear) _stream.ClearLine();
            else { _stream.RenderToolRunning(st, null); console.WriteLine(); }
        }
        _spinCurrent = false;
        _spinCallId = null;
    }

    private void Tick()
    {
        using var entered = gate.TryEnter();
        if (entered is null || !_spinCurrent || _spinStatus is not { } st) return;
        if (gate.Version != _spinVersion + 1) { _spinCurrent = false; return; } // someone else wrote: leave the line alone
        _stream.RenderToolRunning(st, ++_spinFrame);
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
            case LessonsRecalled lr:
                _stream.Complete();
                Dim($"{theme.Bullet} recalled {lr.Titles.Count} lesson(s): {string.Join("; ", lr.Titles)}");
                break;
            case ApprovalResolved r when r.Decision == AgentDecision.Reject:
                { console.Write(new Text($"{theme.Cross} ", theme.Error)); Dim($"{r.ToolName} rejected"); }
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
                if (done.InputTokens is not null || done.OutputTokens is not null) usage?.Add(done.InputTokens, done.OutputTokens, done.LastInputTokens);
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
