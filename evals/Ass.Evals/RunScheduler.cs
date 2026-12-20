namespace Ass.Evals;

/// <summary>One planned run: <paramref name="Run"/> is 1-based within its task.</summary>
public sealed record PlannedRun(EvalTask Task, int Run);

/// <summary>Runs jobs with bounded concurrency while reporting results in plan order.</summary>
public static class RunScheduler
{
    /// <summary>The order runs are reported in: task by task, repeats of one task together.</summary>
    public static IReadOnlyList<PlannedRun> Plan(IEnumerable<EvalTask> tasks, int repeat) =>
        tasks.SelectMany(t => Enumerable.Range(1, repeat).Select(r => new PlannedRun(t, r))).ToList();

    /// <summary>
    /// Starts jobs in order, at most <paramref name="parallel"/> at a time. <paramref name="onCompleted"/> is called once per job, in job order
    /// and never concurrently, as soon as the job and every job before it have finished; with <paramref name="parallel"/> 1 that is before
    /// the next job starts. Once <paramref name="ct"/> is cancelled no further job is started; jobs already running are awaited.
    /// Returns the results of the started jobs (a prefix of <paramref name="jobs"/>), in job order.
    /// </summary>
    public static async Task<IReadOnlyList<TResult>> RunAsync<TJob, TResult>(
        IReadOnlyList<TJob> jobs, int parallel, Func<TJob, CancellationToken, Task<TResult>> run,
        Action<TJob, TResult>? onCompleted = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(parallel, 1);
        var results = new TResult[jobs.Count];
        var done = new bool[jobs.Count];
        var gate = new object();
        var next = 0;
        var running = new List<Task>(jobs.Count);
        using var slots = new SemaphoreSlim(parallel, parallel);

        async Task RunOne(int i)
        {
            try
            {
                var r = await run(jobs[i], ct).ConfigureAwait(false);
                lock (gate)
                {
                    results[i] = r;
                    done[i] = true;
                    for (; next < jobs.Count && done[next]; next++) onCompleted?.Invoke(jobs[next], results[next]);
                }
            }
            finally { slots.Release(); }
        }

        for (var i = 0; i < jobs.Count; i++)
        {
            try { await slots.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            if (ct.IsCancellationRequested) { slots.Release(); break; }
            var index = i;
            running.Add(Task.Run(() => RunOne(index), CancellationToken.None));
        }

        await Task.WhenAll(running).ConfigureAwait(false);
        return results.AsSpan(0, running.Count).ToArray();
    }
}
