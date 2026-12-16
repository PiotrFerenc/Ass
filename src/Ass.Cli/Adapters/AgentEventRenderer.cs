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

    /// <summary>Last error seen in the stream (null when the turn ended cleanly).</summary>
    public string? LastError { get; private set; }

    public void BeginTurn()
    {
        _stream = new StreamingRenderer(console, theme);
        _calls.Clear();
        LastError = null;
    }

    public void Render(AgentEvent ev)
    {
        using var _ = gate.Enter();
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
                _stream.RenderToolCall(new ToolCallStatus(s.ToolName, summary, ToolCallState.Started));
                break;
            }
            case ToolCallCompleted c:
            {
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
                    Dim($"{done.InputTokens ?? 0} in · {done.OutputTokens ?? 0} out tokens");
                break;
        }
    }

    private void Dim(string text)
    {
        console.Write(new Text(text, theme.Dim));
        console.WriteLine();
    }
}
