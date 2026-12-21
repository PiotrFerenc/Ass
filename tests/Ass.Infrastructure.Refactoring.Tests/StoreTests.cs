using Ass.Infrastructure.Refactoring.Internal;
using Microsoft.Extensions.Time.Testing;

namespace Ass.Infrastructure.Refactoring.Tests;

public class StoreTests
{
    private static PendingChange Make(string id, DateTimeOffset at) => new(id, "d", [], at);

    [Fact]
    public void Capacity_EvictsOldest()
    {
        var store = new PreviewStore(capacity: 2);
        var t = DateTimeOffset.UtcNow;
        store.Add(Make("a", t)); store.Add(Make("b", t.AddSeconds(1))); store.Add(Make("c", t.AddSeconds(2)));
        Assert.Equal(2, store.Count);
        Assert.False(store.TryGet("a", out _));
        Assert.True(store.TryGet("c", out _));
    }

    [Fact]
    public void Ttl_ExpiresEntries()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new PreviewStore(8, TimeSpan.FromMinutes(1), clock);
        store.Add(Make("a", clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(store.TryGet("a", out _));
    }

    [Fact]
    public void Reset_AtATurnBoundary_DropsOnlyExpiredEntries_ClearDropsAll()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new PreviewStore(8, TimeSpan.FromMinutes(30), clock);
        store.Add(Make("old", clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromMinutes(20));
        store.Add(Make("fresh", clock.GetUtcNow()));

        store.Reset();
        Assert.True(store.TryGet("old", out _));
        Assert.True(store.TryGet("fresh", out _));

        clock.Advance(TimeSpan.FromMinutes(11));
        store.Reset();
        Assert.False(store.TryGet("old", out _));
        Assert.True(store.TryGet("fresh", out _));

        store.Clear();
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void Defaults_AreBounded_32Entries_30Minutes()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new PreviewStore(clock: clock);
        for (var i = 0; i < 40; i++) store.Add(Make("p" + i, clock.GetUtcNow().AddMilliseconds(i)));
        Assert.Equal(32, store.Count);
        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(0, store.Count);
    }
}
