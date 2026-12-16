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
}
