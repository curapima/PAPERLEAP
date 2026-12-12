namespace PAPERLEAP.Rendering;

public sealed class ByteBudgetLruCache<TKey, TValue> where TKey : notnull
{
    private sealed class Entry(
        TKey key,
        TValue value,
        long size,
        CacheRetention retention)
    {
        public TKey Key { get; } = key;
        public TValue Value { get; } = value;
        public long Size { get; } = size;
        public CacheRetention Retention { get; set; } = retention;
    }

    private readonly object _gate = new();
    private readonly Dictionary<TKey, LinkedListNode<Entry>> _entries = new();
    private readonly LinkedList<Entry>[] _lruByRetention =
        Enumerable.Range(0, Enum.GetValues<CacheRetention>().Length)
            .Select(_ => new LinkedList<Entry>())
            .ToArray();
    private readonly Func<TValue, long> _sizeOf;
    private readonly long _budget;
    private long _used;
    private long _protectedBytes;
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
        CacheRetention minimumRetention = CacheRetention.Transient,
        bool recordMiss = true)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var node))
            {
                if (recordMiss)
                {
                    _misses++;
                }

                value = default;
                return false;
            }

            _hits++;
            if (node.Value.Retention < minimumRetention)
            {
                RemoveFromRetentionList(node);
                node.Value.Retention = minimumRetention;
                AddToRetentionList(node);
            }
            else
            {
                var lru = GetRetentionList(node.Value.Retention);
                if (!ReferenceEquals(lru.First, node))
                {
                    lru.Remove(node);
                    lru.AddFirst(node);
                }
            }

            value = node.Value.Value;
            return true;
        }
    }

    public bool ContainsKey(TKey key)
    {
        lock (_gate)
        {
            return _entries.ContainsKey(key);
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
                RemoveFromRetentionList(existing);
                _used -= existing.Value.Size;
            }

            var node = new LinkedListNode<Entry>(new Entry(key, value, size, retention));
            AddToRetentionList(node);
            _entries.Add(key, node);
            _used += size;

            while (_used > _budget && FindEvictionCandidate() is { } tail)
            {
                RemoveFromRetentionList(tail);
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
            foreach (var lru in _lruByRetention)
            {
                lru.Clear();
            }
            _used = 0;
            _protectedBytes = 0;
        }
    }

    private LinkedListNode<Entry>? FindEvictionCandidate()
    {
        // Retention levels are ordered from cheapest to most valuable. Keeping one
        // LRU list per level avoids walking the entire cache every time a large page
        // pushes it over budget.
        foreach (var lru in _lruByRetention)
        {
            if (lru.Last is { } candidate)
            {
                return candidate;
            }
        }

        return null;
    }

    private LinkedList<Entry> GetRetentionList(CacheRetention retention) =>
        _lruByRetention[(int)retention];

    private void AddToRetentionList(LinkedListNode<Entry> node)
    {
        var list = GetRetentionList(node.Value.Retention);
        list.AddFirst(node);
        if (node.Value.Retention != CacheRetention.Protected) return;

        // Without aging, a long reading session eventually protects every byte and
        // each newly decoded prefetch evicts itself. Keep at least the latest page.
        _protectedBytes += node.Value.Size;
        while (_protectedBytes > _budget - _budget / 4 && list.Count > 1)
        {
            var oldest = list.Last!;
            RemoveFromRetentionList(oldest);
            oldest.Value.Retention = CacheRetention.Normal;
            GetRetentionList(CacheRetention.Normal).AddFirst(oldest);
        }
    }

    private void RemoveFromRetentionList(LinkedListNode<Entry> node)
    {
        if (node.Value.Retention == CacheRetention.Protected) _protectedBytes -= node.Value.Size;
        GetRetentionList(node.Value.Retention).Remove(node);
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
