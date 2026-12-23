using Ass.Domain.Common;

namespace Ass.Application.Common;

/// <summary>Works on the entries of a list side by side. Results always keep the order of the entries.</summary>
public static class Bounded
{
    /// <summary>Files (or other independent entries) worked on at the same time.</summary>
    public static int Files { get; } = Math.Clamp(Environment.ProcessorCount, 2, 8);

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

    /// <summary>
    /// Like <see cref="MapAsync"/>, but on worker threads, for work that computes or blocks. The function must not change anything the calls
    /// share. An exception stops the calls that have not started.
    /// </summary>
    public static async Task<TOut[]> ComputeAsync<TIn, TOut>(IReadOnlyList<TIn> items, int maxConcurrency, Func<TIn, CancellationToken, Task<TOut>> map, CancellationToken ct)
    {
        var results = new TOut[items.Count];
        if (items.Count == 1) { ct.ThrowIfCancellationRequested(); results[0] = await map(items[0], ct).ConfigureAwait(false); }
        else
            await Parallel.ForEachAsync(Enumerable.Range(0, items.Count), new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxConcurrency), CancellationToken = ct },
                async (i, token) => results[i] = await map(items[i], token).ConfigureAwait(false)).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// Carries out checked changes that do not depend on each other. Every one is tried, whatever happens to the others, and none is cancelled:
    /// a call that stops half-way could not say what it did. The result has the error of each entry, null where it succeeded.
    /// </summary>
    public static Task<Error?[]> ChangeAsync<T>(IReadOnlyList<T> items, string failureCode, Func<T, Task<Error?>> change) =>
        ComputeAsync(items, Files, async (item, _) =>
        {
            try { return await change(item).ConfigureAwait(false); }
            catch (Exception ex) { return Error.Of(failureCode, ex.Message); }
        }, CancellationToken.None);

    /// <summary>One error for the changes that failed, which also names those that are done; null when all succeeded.</summary>
    public static Error? Failure(IReadOnlyList<Error?> errors, IReadOnlyList<string> names)
    {
        var failed = Enumerable.Range(0, errors.Count).Where(i => errors[i] is not null).ToList();
        if (failed.Count == 0) return null;
        var done = names.Where((_, i) => errors[i] is null).ToList();
        return Error.Of(errors[failed[0]]!.Code, $"{failed.Count} of {errors.Count} changes failed:{string.Concat(failed.Select(i => $"\n  '{names[i]}': {errors[i]!.Message}"))}\n"
            + (done.Count == 0 ? "Nothing else was changed." : $"Already changed: {string.Join(", ", done)}."));
    }
}
