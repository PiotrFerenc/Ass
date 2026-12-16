namespace Ass.Cli.Adapters;

/// <summary>
/// Serialises console output between the event consumer (main loop) and approval prompts, which run on the agent's
/// background pump while the consumer is still draining events.
/// </summary>
public sealed class ConsoleGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public IDisposable Enter()
    {
        _gate.Wait();
        return new Releaser(_gate);
    }

    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser(_gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release(); }
    }
}
