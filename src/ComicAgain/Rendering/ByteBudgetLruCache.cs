namespace ComicAgain.Rendering;

public sealed class ByteBudgetLruCache<TKey, TValue> where TKey : notnull
{
    private sealed record Entry(TKey Key, TValue Value, long Size, CacheRetention Retention);

    private readonly object _gate = new();
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _entries = new();
    private readonly LinkedList<Entry> _lru = new();
    private readonly Func<TValue, long> _sizeOf;
    private readonly long _budget;
    private long _used;
    private long _hits;
    private long _misses;
    private long _evictions;

    public ByteBudgetLruCache(long budget, Func<TValue, long> sizeOf)
    {
        if (budget <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(budget));
        }

        _budget = budget;
        _sizeOf = sizeOf ?? throw new ArgumentNullException(nameof(sizeOf));
    }

    public long UsedBytes
    {
        get
        {
            lock (_gate)
            {
                return _used;
            }
        }
    }

    public long BudgetBytes => _budget;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public CacheStatistics Statistics
    {
        get
        {
            lock (_gate)
            {
                return new CacheStatistics(_entries.Count, _used, _budget, _hits, _misses, _evictions);
            }
        }
    }

    public bool TryGet(
        TKey key,
        out TValue? value,
        CacheRetention minimumRetention = CacheRetention.Transient)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var node))
            {
                _misses++;
                value = default;
                return false;
            }

            _hits++;
            if (node.Value.Retention < minimumRetention)
            {
                node.Value = node.Value with { Retention = minimumRetention };
            }
            _lru.Remove(node);
            _lru.AddFirst(node);
            value = node.Value.Value;
            return true;
        }
    }

    public void Set(
        TKey key,
        TValue value,
        CacheRetention retention = CacheRetention.Normal)
    {
        var size = Math.Max(0, _sizeOf(value));
        lock (_gate)
        {
            if (_entries.Remove(key, out var existing))
            {
                _lru.Remove(existing);
                _used -= existing.Value.Size;
            }

            var node = _lru.AddFirst(new Entry(key, value, size, retention));
            _entries.Add(key, node);
            _used += size;

            while (_used > _budget && FindEvictionCandidate() is { } tail)
            {
                _lru.Remove(tail);
                _entries.Remove(tail.Value.Key);
                _used -= tail.Value.Size;
                _evictions++;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _lru.Clear();
            _used = 0;
        }
    }

    private LinkedListNode<Entry>? FindEvictionCandidate()
    {
        LinkedListNode<Entry>? candidate = null;
        for (var node = _lru.Last; node is not null; node = node.Previous)
        {
            if (candidate is null || node.Value.Retention < candidate.Value.Retention)
            {
                candidate = node;
                if (node.Value.Retention == CacheRetention.Transient)
                {
                    break;
                }
            }
        }

        return candidate;
    }
}

public enum CacheRetention
{
    Transient = 0,
    Normal = 1,
    Protected = 2
}

public readonly record struct CacheStatistics(
    int Count,
    long UsedBytes,
    long BudgetBytes,
    long Hits,
    long Misses,
    long Evictions)
{
    public double HitRate => Hits + Misses == 0 ? 0 : Hits / (double)(Hits + Misses);
}
