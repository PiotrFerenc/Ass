namespace Ass.Cli.Ui;

public enum CancelOutcome { TurnCancelled, ExitRequested, ExitHint }

/// <summary>Ctrl+C handling: cancels the running turn; a second press within 2 s requests exit.</summary>
public sealed class TurnCancellation : IDisposable
{
    public static readonly TimeSpan ExitWindow = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _exit = new();
    private CancellationTokenSource? _turn;
    private DateTimeOffset? _lastPress;
    private bool _attached;

    public TurnCancellation(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public CancellationToken ExitToken => _exit.Token;
    public bool IsTurnActive { get { lock (_gate) return _turn is not null; } }

    /// <summary>Starts a turn; the token is cancelled by Ctrl+C. Dispose the returned scope when the turn ends.</summary>
    public TurnScope BeginTurn(CancellationToken external = default)
    {
        lock (_gate)
        {
            _turn?.Dispose();
            _turn = CancellationTokenSource.CreateLinkedTokenSource(external, _exit.Token);
            return new TurnScope(this, _turn);
        }
    }

    /// <summary>Esc: cancels the running turn, if any. Unlike Ctrl+C it never leads to an exit, however often it is pressed.</summary>
    public void CancelTurn()
    {
        lock (_gate) _turn?.Cancel();
    }

    public CancelOutcome OnCancelPressed()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var second = _lastPress is { } last && now - last <= ExitWindow;
            _lastPress = now;
            if (second)
            {
                _exit.Cancel();
                _turn?.Cancel();
                return CancelOutcome.ExitRequested;
            }
            if (_turn is not null)
            {
                _turn.Cancel();
                return CancelOutcome.TurnCancelled;
            }
            return CancelOutcome.ExitHint;
        }
    }

    /// <summary>Hooks Console.CancelKeyPress. <paramref name="notify"/> is called with the outcome (for messages).</summary>
    public void Attach(Action<CancelOutcome>? notify = null)
    {
        if (_attached) return;
        _attached = true;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            notify?.Invoke(OnCancelPressed());
        };
    }

    private void EndTurn(CancellationTokenSource cts)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_turn, cts)) _turn = null;
        }
        cts.Dispose();
    }

    public void Dispose() => _exit.Dispose();

    public sealed class TurnScope : IDisposable
    {
        private readonly TurnCancellation _owner;
        private readonly CancellationTokenSource _cts;
        private int _disposed;

        internal TurnScope(TurnCancellation owner, CancellationTokenSource cts)
        {
            _owner = owner;
            _cts = cts;
            Token = cts.Token;
        }

        public CancellationToken Token { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.EndTurn(_cts);
        }
    }
}
