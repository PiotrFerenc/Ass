using Ass.Application.Common;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

public class BoundedTests
{
    [Fact]
    public async Task Compute_runs_side_by_side_within_the_limit_and_keeps_the_order()
    {
        int running = 0, most = 0;
        using var together = new CountdownEvent(3);
        var r = await Bounded.ComputeAsync(Enumerable.Range(0, 30).ToList(), 3, (i, _) =>
        {
            var now = Interlocked.Increment(ref running);
            int seen; while (now > (seen = Volatile.Read(ref most)) && Interlocked.CompareExchange(ref most, now, seen) != seen) { }
            if (i < 3) { together.Signal(); Assert.True(together.Wait(TimeSpan.FromSeconds(30))); }   // blocks its thread: only passes when all three run at once
            Interlocked.Decrement(ref running);
            return Task.FromResult(i * 2);
        }, default);
        Assert.Equal(Enumerable.Range(0, 30).Select(i => i * 2), r);
        Assert.Equal(3, most);
        Assert.Empty(await Bounded.ComputeAsync(Array.Empty<int>(), 3, (i, _) => Task.FromResult(i), default));
    }

    [Fact]
    public async Task Compute_stops_when_cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Bounded.ComputeAsync([1], 2, (i, _) => Task.FromResult(i), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Bounded.ComputeAsync([1, 2], 2, (i, _) => Task.FromResult(i), cts.Token));
    }

    [Fact]
    public async Task Every_change_is_tried_and_the_error_names_what_failed_and_what_is_done()
    {
        var tried = 0;
        var errors = await Bounded.ChangeAsync(["a", "b", "c", "d"], "x.failed", n =>
        {
            Interlocked.Increment(ref tried);
            return n == "a" ? throw new InvalidOperationException("boom") : Task.FromResult(n == "c" ? Error.Of("x.other", "no") : null);
        });
        Assert.Equal(4, tried);
        Assert.Equal(Error.Of("x.failed", "2 of 4 changes failed:\n  'a': boom\n  'c': no\nAlready changed: b, d."), Bounded.Failure(errors, ["a", "b", "c", "d"]));
        Assert.Null(Bounded.Failure([null, null], ["a", "b"]));
        Assert.EndsWith("Nothing else was changed.", Bounded.Failure([Error.Of("x", "m")], ["a"])!.Message);
    }
}
