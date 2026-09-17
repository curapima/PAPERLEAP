using System.Text.Json;

namespace PAPERLEAP.Library;

public sealed record LocalReadingProgress(string Path, int PageIndex, int PageCount, DateTimeOffset UpdatedAt)
{
    public double Percent => PageCount <= 0 ? 0 : 100d * Math.Clamp(PageIndex + 1, 0, PageCount) / PageCount;
}

public sealed class ReadingHistoryStore
{
    private readonly string _path;
    private readonly Dictionary<string, LocalReadingProgress> _entries = new(StringComparer.OrdinalIgnoreCase);

    public ReadingHistoryStore(string path)
    {
        _path = path;
        try
        {
            if (!File.Exists(path)) return;
            foreach (var entry in JsonSerializer.Deserialize<LocalReadingProgress[]>(File.ReadAllText(path)) ?? [])
                if (entry.PageCount > 0 && entry.PageIndex >= 0 && !string.IsNullOrWhiteSpace(entry.Path))
                    _entries[System.IO.Path.GetFullPath(entry.Path)] = entry;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
    }

    public LocalReadingProgress? Find(string path) => _entries.GetValueOrDefault(System.IO.Path.GetFullPath(path));

    public IReadOnlyList<LocalReadingProgress> RecentBooks => _entries.Values
        .OrderByDescending(entry => entry.UpdatedAt).ToArray();

    public string? LatestBook(IEnumerable<string> paths) => paths
        .Select(Find).Where(entry => entry is not null)
        .OrderByDescending(entry => entry!.UpdatedAt).FirstOrDefault()?.Path;

    public void Record(string path, int pageIndex, int pageCount)
    {
        if (pageCount <= 0) return;
        path = System.IO.Path.GetFullPath(path);
        _entries[path] = new(path, Math.Clamp(pageIndex, 0, pageCount - 1), pageCount, DateTimeOffset.UtcNow);
    }

    public void Save()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_path))!);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_entries.Values));
        File.Move(temporary, _path, overwrite: true);
    }
}
