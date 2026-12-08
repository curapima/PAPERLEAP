using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PAPERLEAP.Online;

public sealed record OnlineReadingProgress(string ChapterId, string ChapterTitle, string Group,
    int PageIndex, int PageCount, DateTimeOffset ReadAt);

public sealed record OnlineShelfEntry(string SourceId, string SourceName, string Website,
    OnlineComic Comic, DateTimeOffset AddedAt, bool IsOnShelf = true, OnlineReadingProgress? Progress = null);

/// <summary>Local shelf metadata, independent of plugins, network access and the evictable image cache.</summary>
public sealed class OnlineShelfStore
{
    private sealed record ShelfFile(int Version, List<OnlineShelfEntry> Entries);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private readonly string _coverDirectory;
    private readonly SemaphoreSlim _writer = new(1);
    private readonly object _gate = new();
    private List<OnlineShelfEntry> _entries = [];
    private Dictionary<(string SourceId, string ComicId), OnlineShelfEntry> _entryMap = new();
    private bool _readOnly;
    public string? LoadWarning { get; private set; }

    public OnlineShelfStore(string path)
    {
        _path = Path.GetFullPath(path);
        _coverDirectory = Path.Combine(Path.GetDirectoryName(_path)!, "shelf-covers");
        if (!File.Exists(_path)) return;
        try { _entries = ReadFile(_path); RebuildMapLocked(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            try
            {
                _entries = ReadFile(_path + ".bak");
                RebuildMapLocked();
                LoadWarning = "书架文件无法读取，已从上一次备份恢复。";
            }
            catch (Exception backupError) when (backupError is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                _readOnly = true;
                LoadWarning = "书架文件无法读取，原文件已保留；请恢复 online-shelf.json 或其备份后重启。";
            }
        }
    }

    public IReadOnlyList<OnlineShelfEntry> Books
    {
        get { lock (_gate) return _entries.Where(e => e.IsOnShelf)
            .OrderByDescending(e => e.Progress?.ReadAt ?? e.AddedAt).ToArray(); }
    }

    public IReadOnlyList<OnlineShelfEntry> RecentBooks
    {
        get { lock (_gate) return _entries.Where(e => e.Progress is not null)
            .OrderByDescending(e => e.Progress!.ReadAt).ToArray(); }
    }

    public Task RecordReadingAsync(string sourceId, string sourceName, string website, OnlineComic comic,
        OnlineReadingProgress progress) => ChangeAsync(entries =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(comic.Id);
        var index = entries.FindIndex(e => e.SourceId == sourceId && e.Comic.Id == comic.Id);
        var normalized = progress with { PageIndex = Math.Clamp(progress.PageIndex, 0, Math.Max(0, progress.PageCount - 1)) };
        if (index < 0)
            entries.Add(new(sourceId, sourceName, website, comic, DateTimeOffset.UtcNow, false, normalized));
        else
        {
            if (entries[index].Progress is { } previous && previous.ReadAt > progress.ReadAt) return false;
            entries[index] = entries[index] with { SourceName = sourceName, Website = website, Comic = comic, Progress = normalized };
        }
        return true;
    });

    public OnlineShelfEntry? Find(string sourceId, string comicId)
    {
        lock (_gate) return _entryMap.GetValueOrDefault((sourceId, comicId));
    }

    public Task AddAsync(string sourceId, string sourceName, string website, OnlineComic comic,
        OnlineReadingProgress? progress = null) => ChangeAsync(entries =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(comic.Id);
        var index = entries.FindIndex(e => e.SourceId == sourceId && e.Comic.Id == comic.Id);
        if (index < 0) entries.Add(new(sourceId, sourceName, website, comic, DateTimeOffset.UtcNow, Progress: progress));
        else entries[index] = entries[index] with
        {
            SourceName = sourceName, Website = website, Comic = comic, IsOnShelf = true,
            Progress = progress ?? entries[index].Progress
        };
        return true;
    });

    public Task SetOnShelfAsync(string sourceId, string comicId, bool onShelf) => ChangeAsync(entries =>
    {
        var index = entries.FindIndex(e => e.SourceId == sourceId && e.Comic.Id == comicId);
        if (index < 0 || entries[index].IsOnShelf == onShelf) return false;
        entries[index] = entries[index] with { IsOnShelf = onShelf };
        return true;
    });

    public Task SaveProgressAsync(string sourceId, string comicId, OnlineReadingProgress progress) => ChangeAsync(entries =>
    {
        var index = entries.FindIndex(e => e.SourceId == sourceId && e.Comic.Id == comicId);
        if (index < 0) return false; // Browsing does not automatically add books to the shelf.
        if (entries[index].Progress is { } previous && previous.ReadAt > progress.ReadAt) return false;
        entries[index] = entries[index] with { Progress = progress with
        { PageIndex = Math.Clamp(progress.PageIndex, 0, Math.Max(0, progress.PageCount - 1)) } };
        return true;
    });

    public string CoverPath(string sourceId, string comicId) => Path.Combine(_coverDirectory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId + "\n" + comicId))) + ".png");

    public Task SaveCoverAsync(string sourceId, string comicId, byte[] png) => Task.Run(() =>
    {
        if (png.Length is 0 or > 5 * 1024 * 1024) return;
        Directory.CreateDirectory(_coverDirectory);
        var path = CoverPath(sourceId, comicId);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllBytes(temporary, png); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    });

    private async Task ChangeAsync(Func<List<OnlineShelfEntry>, bool> change)
    {
        await _writer.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_readOnly) throw new IOException(LoadWarning);
            List<OnlineShelfEntry> next;
            lock (_gate) next = [.. _entries];
            if (!change(next)) return;
            await Task.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        JsonSerializer.Serialize(stream, new ShelfFile(1, next), JsonOptions);
                        stream.Flush(flushToDisk: true);
                    }
                    if (File.Exists(_path)) File.Replace(temporary, _path, _path + ".bak");
                    else File.Move(temporary, _path);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }).ConfigureAwait(false);
            lock (_gate)
            {
                _entries = next;
                RebuildMapLocked();
            }
        }
        finally { _writer.Release(); }
    }

    private void RebuildMapLocked()
    {
        var map = new Dictionary<(string SourceId, string ComicId), OnlineShelfEntry>(_entries.Count);
        foreach (var entry in _entries)
        {
            map[(entry.SourceId, entry.Comic.Id)] = entry;
        }
        _entryMap = map;
    }

    private static List<OnlineShelfEntry> ReadFile(string path)
    {
        var file = JsonSerializer.Deserialize<ShelfFile>(File.ReadAllText(path));
        if (file is null || file.Version != 1 || file.Entries is null || file.Entries.Any(e =>
                e is null || string.IsNullOrWhiteSpace(e.SourceId) || e.Comic is null || string.IsNullOrWhiteSpace(e.Comic.Id)))
            throw new InvalidDataException("书架文件格式不兼容。");
        return file.Entries.DistinctBy(e => (e.SourceId, e.Comic.Id)).ToList();
    }
}
