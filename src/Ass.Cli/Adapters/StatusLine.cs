using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;

namespace Ass.Cli.Adapters;

/// <summary>
/// The one place that knows what the status bar has to show. Nobody hands it values: it reads the current state (mode, model, todos,
/// usage, branch) whenever it paints, so no caller can paint a bar with a part missing. A timer compares that state and the terminal
/// size with what is on screen, which covers every change without an event: a resize (a poll works on Windows too, where there is no
/// SIGWINCH), a branch switched in another terminal, tokens of a sub-agent reported late.
/// </summary>
public sealed class StatusLine(StatusBar bar, ISessionControl session, ConsoleGate gate, string workspaceRoot, SessionUsage? usage = null, TypeAhead? typeAhead = null) : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    /// <summary>The branch is read on every eighth tick (two seconds).</summary>
    private const int BranchTicks = 8;

    private StatusBarContent? _painted;
    private volatile string? _branch;
    private Timer? _timer;
    private int _ticks;
    private int _ticking;

    public bool IsEnabled => bar.IsEnabled;

    /// <summary>Reserves the row and starts to follow changes. The gate must be held.</summary>
    public void Enable()
    {
        bar.Enable();
        _timer ??= new Timer(_ => Tick(), null, TimeSpan.Zero, Interval);
    }

    /// <summary>Gives the row back. The gate must be held, or nobody else be writing any more.</summary>
    public void Disable()
    {
        Dispose();
        bar.Disable();
    }

    /// <summary>Draws the current state. The gate must be held.</summary>
    public void Paint()
    {
        var content = Current();
        bar.Render(content);
        _painted = content;
    }

    /// <summary><see cref="Paint"/> for a caller that does not hold the gate.</summary>
    public void Refresh()
    {
        using var _ = gate.EnterAside();
        Paint();
    }

    private StatusBarContent Current()
    {
        var todos = session.Todos;
        return new StatusBarContent(session.Model, session.Mode, workspaceRoot, usage?.FormatCompact(), usage?.ContextPercent, usage?.ContextNearLimit ?? false,
            _branch, todos.Count(t => t.Status == TodoStatus.Done), todos.Count, typeAhead?.Typed);
    }

    /// <summary>
    /// Repaints when something differs from what is on screen. While somebody writes or a prompt is open the change waits for a later
    /// tick. The branch is read here, on the timer's thread and without the gate, so a slow disk delays nothing but the branch.
    /// </summary>
    internal void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) != 0) return;
        try
        {
            if (_ticks++ % BranchTicks == 0) _branch = GitHead.Read(workspaceRoot);
            if (!bar.SizeChanged && Current() == _painted) return;
            using var entered = gate.TryEnterAside();
            if (entered is not null) Paint();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }   // the terminal is going away; an exception here would end the process
        finally { Volatile.Write(ref _ticking, 0); }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }
}
