using PAPERLEAP.Rendering;

namespace PAPERLEAP.Tests;

public sealed class ByteBudgetLruCacheTests
{
    [Fact]
    public void LeastRecentlyUsedItem_IsEvictedAtBudget()
    {
        var cache = new ByteBudgetLruCache<string, byte[]>(10, value => value.Length);
        cache.Set("a", new byte[4]);
        cache.Set("b", new byte[4]);
        Assert.True(cache.TryGet("a", out _));

        cache.Set("c", new byte[4]);

        Assert.True(cache.TryGet("a", out _));
        Assert.False(cache.TryGet("b", out _));
        Assert.True(cache.TryGet("c", out _));
        Assert.Equal(8, cache.UsedBytes);
    }

    [Fact]
    public void TransientItem_IsEvictedBeforeProtectedItem()
    {
        var cache = new ByteBudgetLruCache<string, byte[]>(8, value => value.Length);
        cache.Set("protected", new byte[4], CacheRetention.Protected);
        cache.Set("transient", new byte[4], CacheRetention.Transient);

        cache.Set("new", new byte[4], CacheRetention.Normal);

        Assert.True(cache.TryGet("protected", out _));
        Assert.False(cache.TryGet("transient", out _));
        Assert.True(cache.TryGet("new", out _));
        Assert.Equal(1, cache.Statistics.Evictions);
    }

    [Fact]
    public void PromotedItem_MovesToProtectedRetentionList()
    {
        var cache = new ByteBudgetLruCache<string, byte[]>(8, value => value.Length);
        cache.Set("promoted", new byte[4], CacheRetention.Transient);
        Assert.True(cache.TryGet("promoted", out _, CacheRetention.Protected));
        cache.Set("normal", new byte[4], CacheRetention.Normal);

        cache.Set("new", new byte[4], CacheRetention.Normal);

        Assert.True(cache.TryGet("promoted", out _));
        Assert.False(cache.TryGet("normal", out _));
        Assert.True(cache.TryGet("new", out _));
    }
}
