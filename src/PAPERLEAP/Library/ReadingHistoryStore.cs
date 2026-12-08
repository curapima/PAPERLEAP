using System.Text.Json;

namespace PAPERLEAP.Library;

public sealed record LocalReadingProgress(string Path, int PageIndex, int PageCount, DateTimeOffset UpdatedAt)
{
    public double Percent => PageCount <= 0 ? 0 : 100d * Math.Clamp(PageIndex + 1, 0, PageCount) / PageCount;
}

public sealed class ReadingHistoryStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Dictionary<string, LocalReadingProgress> _entries = new(StringComparer.OrdinalIgnoreCase);

    public ReadingHistoryStore(string path)
    {
        _path = path;
        try
        {
            if (!File.Exists(path)) return;
            foreach (var entry in JsonSerializer.Deserialize<LocalReadingProgress[]>(File.ReadAllText(path)) ?? [])
            {
                if (entry.PageCount > 0 && entry.PageIndex >= 0 && !string.IsNullOrWhiteSpace(entry.Path))
                {
                    _entries[System.IO.Path.GetFullPath(entry.Path)] = entry;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
    }

    public LocalReadingProgress? Find(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        lock (_gate)
        {
            return _entries.GetValueOrDefault(full);
        }
    }

    public IReadOnlyList<LocalReadingProgress> RecentBooks
    {
        get
        {
            lock (_gate)
            {
                return _entries.Values.OrderByDescending(entry => entry.UpdatedAt).ToArray();
            }
        }
    }

    public string? LatestBook(IEnumerable<string> paths)
    {
        lock (_gate)
        {
            LocalReadingProgress? latest = null;
            foreach (var path in paths)
            {
                if (_entries.TryGetValue(System.IO.Path.GetFullPath(path), out var entry)
                    && (latest is null || entry.UpdatedAt > latest.UpdatedAt))
                {
                    latest = entry;
                }
            }

            return latest?.Path;
        }
    }

    public void Record(string path, int pageIndex, int pageCount)
    {
        if (pageCount <= 0) return;
        var full = System.IO.Path.GetFullPath(path);
        var item = new LocalReadingProgress(full, Math.Clamp(pageIndex, 0, pageCount - 1), pageCount, DateTimeOffset.UtcNow);
        lock (_gate)
        {
            _entries[full] = item;
        }
    }

    public bool Remove(string path)
    {
        var full = System.IO.Path.GetFullPath(path);
        lock (_gate)
        {
            return _entries.Remove(full);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    public void Save()
    {
        LocalReadingProgress[] snapshot;
        lock (_gate)
        {
            snapshot = _entries.Values.ToArray();
        }

        _writeGate.Wait();
        try
        {
            WriteSnapshot(snapshot);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task SaveAsync()
    {
        LocalReadingProgress[] snapshot;
        lock (_gate)
        {
            snapshot = _entries.Values.ToArray();
        }

        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() => WriteSnapshot(snapshot)).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private void WriteSnapshot(LocalReadingProgress[] snapshot)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path))!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(snapshot));
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); } catch (IOException) { }
            }
        }
    }
}
