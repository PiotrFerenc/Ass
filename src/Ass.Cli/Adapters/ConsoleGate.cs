namespace Ass.Cli.Adapters;

/// <summary>
/// Serialises console output between the event consumer (main loop) and approval prompts, which run on the agent's
/// background pump while the consumer is still draining events.
/// </summary>
public sealed class ConsoleGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    private long _version;

    /// <summary>Incremented on every successful entry; lets a writer detect that someone else wrote in between.</summary>
    public long Version => Interlocked.Read(ref _version);

    public IDisposable Enter()
    {
        _gate.Wait();
        Interlocked.Increment(ref _version);
        return new Releaser(_gate);
    }

    /// <summary>Non-blocking entry for background animation ticks.</summary>
    public IDisposable? TryEnter()
    {
        if (!_gate.Wait(0)) return null;
        Interlocked.Increment(ref _version);
        return new Releaser(_gate);
    }

    /// <summary>
    /// Entry for a writer that leaves no trace where others write: it puts the cursor back and only touches rows of its own (the status
    /// bar). It does not count as a write, so an animated line keeps running and finished tool lines can still be rewound.
    /// </summary>
    public IDisposable EnterAside()
    {
        _gate.Wait();
        return new Releaser(_gate);
    }

    /// <summary>Non-blocking <see cref="EnterAside"/>; null when somebody is writing or a prompt is open.</summary>
    public IDisposable? TryEnterAside() => _gate.Wait(0) ? new Releaser(_gate) : null;

    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        Interlocked.Increment(ref _version);
        return new Releaser(_gate);
    }

    /// <summary>Called with the gate held before a prompt writes, so that the owner of an unfinished line can end or erase it.</summary>
    public Action? BeforePrompt { get; set; }

    /// <summary>
    /// Entry for a prompt shown during a turn. The prompt can get here before the consumer has seen the event that announces it,
    /// so an animated line or an open line of text may still be under the cursor.
    /// </summary>
    public async Task<IDisposable> EnterPromptAsync(CancellationToken ct)
    {
        var entered = await EnterAsync(ct).ConfigureAwait(false);
        try { BeforePrompt?.Invoke(); }
        catch { entered.Dispose(); throw; }
        return entered;
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release(); }
    }
}
