using System.Text;
using Ass.Cli.Ui;

namespace Ass.Cli.Adapters;

/// <summary>
/// Reads the keyboard while a turn runs: Esc cancels the turn, a line ended with Enter waits as the next message, and what is typed
/// but not sent is handed to the line editor afterwards. The text is shown in the row above the status bar, never in the output.
/// A prompt takes the keys over (see <see cref="ConsoleGate.EnterPromptAsync"/>), but only after a pause in typing: a letter of a
/// sentence must not approve anything.
/// </summary>
public sealed class TypeAhead(IKeySource? keys, ConsoleGate gate, TurnCancellation cancellation, TimeProvider? time = null)
{
    /// <summary>No key for this long means that the user has stopped typing.</summary>
    internal static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(700);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly List<string> _queue = [];
    private readonly StringBuilder _draft = new();
    private DateTimeOffset _lastKey = DateTimeOffset.MinValue;
    private CancellationTokenSource? _stop;
    private CancellationTokenSource _reading = new();   // cancelled while a prompt has the keys
    private TaskCompletionSource _resumed = new();
    private Task _loop = Task.CompletedTask;

    /// <summary>Called on the reader's thread after the text or the queue changed.</summary>
    public Action? Changed { get; set; }

    /// <summary>What to show while a turn runs; null when nothing is typed or queued.</summary>
    public TypedText? Typed
    {
        get { lock (_lock) return _stop is null || (_draft.Length == 0 && _queue.Count == 0) ? null : new TypedText(_draft.ToString(), _queue.Count); }
    }

    /// <summary>Starts to read. Does nothing without a key source (redirected input).</summary>
    public void Begin()
    {
        if (keys is null || _stop is not null) return;
        var stop = new CancellationTokenSource();
        lock (_lock) { _stop = stop; _reading = new CancellationTokenSource(); }
        gate.WhenQuiet = WhenQuietAsync;
        gate.TakeKeys = TakeKeys;
        _loop = Task.Factory.StartNew(() => Read(keys, stop.Token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Stops reading; a key read still in flight goes to whoever reads next.</summary>
    public async Task EndAsync()
    {
        if (_stop is not { } stop) return;
        gate.WhenQuiet = null;
        gate.TakeKeys = null;
        await stop.CancelAsync().ConfigureAwait(false);
        await _loop.ConfigureAwait(false);
        lock (_lock) _stop = null;
        stop.Dispose();
    }

    /// <summary>The oldest queued message, or null.</summary>
    public string? TakeNext()
    {
        lock (_lock)
        {
            if (_queue.Count == 0) return null;
            var next = _queue[0];
            _queue.RemoveAt(0);
            return next;
        }
    }

    /// <summary>The text typed but not sent; empty when there is none.</summary>
    public string TakeDraft()
    {
        lock (_lock)
        {
            var text = _draft.ToString();
            _draft.Clear();
            return text;
        }
    }

    /// <summary>
    /// After a cancelled or failed turn: the queued messages were written for a turn that went well, so they become unsent text again
    /// and the user decides.
    /// </summary>
    public void Unqueue()
    {
        lock (_lock)
        {
            if (_queue.Count == 0) return;
            if (_draft.Length > 0) _queue.Add(_draft.ToString());
            _draft.Clear().AppendJoin('\n', _queue);
            _queue.Clear();
        }
    }

    private async Task WhenQuietAsync(CancellationToken ct)
    {
        while (true)
        {
            TimeSpan left;
            lock (_lock) left = Pause - (_time.GetUtcNow() - _lastKey);
            if (left <= TimeSpan.Zero) return;
            await Task.Delay(left, _time, ct).ConfigureAwait(false);
        }
    }

    private IDisposable TakeKeys()
    {
        lock (_lock)
        {
            _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _reading.Cancel();
        }
        return new Resume(this);
    }

    private sealed class Resume(TypeAhead owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._lock)
            {
                owner._reading = new CancellationTokenSource();
                owner._resumed.TrySetResult();
            }
        }
    }

    private void Read(IKeySource source, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            CancellationToken reading;
            Task resumed;
            lock (_lock) { reading = _reading.Token; resumed = _resumed.Task; }
            try
            {
                if (reading.IsCancellationRequested) { resumed.Wait(stop); continue; }
                using var either = CancellationTokenSource.CreateLinkedTokenSource(stop, reading);
                var key = source.ReadKey(either.Token);
                lock (_lock) _lastKey = _time.GetUtcNow();
                Handle(source, key);
                if (!source.KeyAvailable) Changed?.Invoke();   // once for a whole paste
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { return; }   // the terminal is gone
        }
    }

    private void Handle(IKeySource source, ConsoleKeyInfo k)
    {
        if (k.Key == ConsoleKey.Escape)
        {
            // Sequences that .NET does not know arrive as Esc and their characters, all at once.
            if (source.KeyAvailable) SkipSequence(source);
            else cancellation.CancelTurn();
            return;
        }
        var alt = k.Modifiers.HasFlag(ConsoleModifiers.Alt);
        var ctrl = k.Modifiers.HasFlag(ConsoleModifiers.Control) && !alt;
        lock (_lock)
        {
            switch (k.Key)
            {
                case ConsoleKey.Enter:
                    // More right behind it: a paste, whose line breaks do not send.
                    if (alt || k.Modifiers.HasFlag(ConsoleModifiers.Shift) || source.KeyAvailable) _draft.Append('\n');
                    else if (_draft.Length > 0 && _draft[^1] == '\\') _draft[^1] = '\n';
                    else if (!string.IsNullOrWhiteSpace(_draft.ToString()))
                    {
                        _queue.Add(_draft.ToString().Trim());
                        _draft.Clear();
                    }
                    return;
                case ConsoleKey.Backspace:
                    if (_draft.Length == 0) return;
                    _draft.Length -= _draft.Length > 1 && char.IsSurrogatePair(_draft[^2], _draft[^1]) ? 2 : 1;
                    return;
                case ConsoleKey.UpArrow:   // take the last queued message back to change it
                    if (_draft.Length > 0 || _queue.Count == 0) return;
                    _draft.Append(_queue[^1]);
                    _queue.RemoveAt(_queue.Count - 1);
                    return;
                case ConsoleKey.U when ctrl:
                    _draft.Clear();
                    return;
                case ConsoleKey.W when ctrl:
                    while (_draft.Length > 0 && char.IsWhiteSpace(_draft[^1])) _draft.Length--;
                    while (_draft.Length > 0 && !char.IsWhiteSpace(_draft[^1])) _draft.Length--;
                    return;
            }
            if (!ctrl && !char.IsControl(k.KeyChar)) _draft.Append(k.KeyChar);
        }
    }

    private static void SkipSequence(IKeySource source)
    {
        if (source.ReadKey().KeyChar != '[') return;
        while (source.KeyAvailable && source.ReadKey().KeyChar is var c && (c < '@' || c > '~')) { }
    }
}
