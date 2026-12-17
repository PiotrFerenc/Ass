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

    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        Interlocked.Increment(ref _version);
        return new Releaser(_gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release(); }
    }
}
