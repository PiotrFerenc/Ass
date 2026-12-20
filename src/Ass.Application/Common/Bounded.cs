namespace Ass.Application.Common;

internal static class Bounded
{
    /// <summary>Maps the items with at most <paramref name="maxConcurrency"/> calls in flight; results keep the order of the items.</summary>
    public static async Task<TOut[]> MapAsync<TIn, TOut>(IReadOnlyList<TIn> items, int maxConcurrency, Func<TIn, Task<TOut>> map, CancellationToken ct)
    {
        if (items.Count == 0) return [];
        using var gate = new SemaphoreSlim(Math.Max(1, maxConcurrency));
        var tasks = new Task<TOut>[items.Count];
        for (var i = 0; i < items.Count; i++) tasks[i] = One(items[i]);
        return await Task.WhenAll(tasks).ConfigureAwait(false);

        async Task<TOut> One(TIn item)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { return await map(item).ConfigureAwait(false); }
            finally { gate.Release(); }
        }
    }
}
