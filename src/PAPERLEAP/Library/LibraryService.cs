using System.Collections.Concurrent;
using System.Text.Json;
using System.Windows.Media.Imaging;
using PAPERLEAP.Domain;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;

namespace PAPERLEAP.Library;

public sealed class LibraryService
{
    private const long CoverCacheBudgetBytes = 96L * 1024 * 1024;
    private readonly string _settingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PAPERLEAP", "libraries.json");
    private readonly ByteBudgetLruCache<CoverCacheKey, CoverCacheEntry> _coverCache =
        new(CoverCacheBudgetBytes, entry => entry.SizeBytes);
    private readonly ConcurrentDictionary<CoverCacheKey, Lazy<Task<CoverCacheEntry>>> _coverLoads = new();

    public IReadOnlyList<string> LoadRoots()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return [];
            return (JsonSerializer.Deserialize<string[]>(File.ReadAllText(_settingsPath)) ?? [])
                .Select(Path.GetFullPath)
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
        catch (JsonException) { return []; }
    }

    public void SaveRoots(IEnumerable<string> roots)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        var values = roots.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        File.WriteAllText(_settingsPath, JsonSerializer.Serialize(values,
            new JsonSerializerOptions { WriteIndented = true }));
    }

    public LibraryItemViewModel[] GetRootItems(IEnumerable<string> roots) => roots
        .Where(Directory.Exists)
        .OrderBy(path => path, NaturalStringComparer.Instance)
        .Select(path => CreateFolderItem(path, isRoot: true))
        .ToArray();

    public LibraryItemViewModel[] GetFolderItems(string folderPath)
    {
        var imageBook = ImageComicDocument.DirectoryContainsImages(folderPath)
            ? new[] { CreateImageFolderBookItem(folderPath) }
            : [];
        var childItems = SafeEnumerateDirectories(folderPath)
            .OrderBy(path => path, NaturalStringComparer.Instance)
            .Select(path => CreateFolderItem(path, isRoot: false));
        var fileBooks = SafeEnumerateFiles(folderPath)
            .Where(path => ComicFileTypes.IsPdf(path) || ComicFileTypes.IsArchive(path))
            .OrderBy(path => path, NaturalStringComparer.Instance)
            .Select(CreateBookItem);
        return imageBook.Concat(childItems).Concat(fileBooks).ToArray();
    }

    public string[] GetBooks(string folderPath)
    {
        var books = SafeEnumerateFiles(folderPath)
            .Where(path => ComicFileTypes.IsPdf(path) || ComicFileTypes.IsArchive(path))
            .Concat(SafeEnumerateDirectories(folderPath)
                .Where(ImageComicDocument.DirectoryContainsImages));
        if (ImageComicDocument.DirectoryContainsImages(folderPath)) books = books.Append(folderPath);
        return books.OrderBy(path => Path.GetFileName(path), NaturalStringComparer.Instance).ToArray();
    }

    public async Task PopulateCoversAsync(LibraryItemViewModel item, CancellationToken cancellationToken)
    {
        var books = item.IsFolder
            ? await Task.Run(() => FindFirstBooks(item.FullPath, 1, cancellationToken), cancellationToken)
            : [item.FullPath];
        for (var index = 0; index < books.Length; index++)
        {
            var cover = await GetCoverAsync(books[index], cancellationToken);
            if (index == 0) item.Cover1 = cover;
            if (index == 1) item.Cover2 = cover;
            if (index == 2) item.Cover3 = cover;
        }
    }

    private static LibraryItemViewModel CreateBookItem(string path) => new()
    {
        Name = Path.GetFileNameWithoutExtension(path),
        FullPath = path,
        IsFolder = false,
        TypeLabel = ComicFileTypes.GetTypeLabel(path)
    };

    private static LibraryItemViewModel CreateImageFolderBookItem(string path) => new()
    {
        Name = $"{new DirectoryInfo(path).Name}（本文件夹）",
        FullPath = path,
        IsFolder = false,
        TypeLabel = "图片漫画"
    };

    private static LibraryItemViewModel CreateFolderItem(string path, bool isRoot) => new()
    {
        Name = new DirectoryInfo(path).Name,
        FullPath = path,
        IsFolder = true,
        TypeLabel = isRoot ? path : "文件夹"
    };

    private async Task<BitmapSource?> GetCoverAsync(string bookPath, CancellationToken cancellationToken)
    {
        try
        {
            var key = GetCoverCacheKey(bookPath);
            if (_coverCache.TryGet(key, out var cached) && cached is not null)
            {
                return cached.Image;
            }

            // Folder cards often share representative books. Coalescing by file identity
            // prevents those cards from opening and decoding the same book concurrently.
            var load = _coverLoads.GetOrAdd(key, _ => new Lazy<Task<CoverCacheEntry>>(
                () => LoadAndCacheCoverAsync(key, bookPath),
                LazyThreadSafetyMode.ExecutionAndPublication));
            return (await load.Value.WaitAsync(cancellationToken)).Image;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<CoverCacheEntry> LoadAndCacheCoverAsync(CoverCacheKey key, string bookPath)
    {
        try
        {
            var loaded = await LoadCoverAsync(bookPath).ConfigureAwait(false);
            _coverCache.Set(key, loaded, CacheRetention.Normal);
            return loaded;
        }
        finally
        {
            _coverLoads.TryRemove(key, out _);
        }
    }

    private static Task<CoverCacheEntry> LoadCoverAsync(string bookPath) => Task.Run(async () =>
    {
        try
        {
            using var document = ComicDocumentFactory.Open(bookPath);
            var rendered = await document.RenderAsync(
                new RenderRequest(0, 360, PageRegion.Full, RenderPurpose.Thumbnail,
                    RenderPriority.Background), CancellationToken.None).ConfigureAwait(false);
            return new CoverCacheEntry(WpfBitmapAdapter.ToBitmapSource(rendered));
        }
        catch (Exception)
        {
            // Cache failures briefly as tiny entries, avoiding repeated attempts every time
            // a directory containing a damaged or password-protected book is revisited.
            return new CoverCacheEntry(null);
        }
    });

    private static string[] FindFirstBooks(string root, int limit, CancellationToken cancellationToken)
    {
        var results = new List<string>(limit);
        var pending = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Enqueue(root);
        while (pending.Count > 0 && results.Count < limit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = pending.Dequeue();
            string fullFolder;
            try { fullFolder = Path.GetFullPath(folder); }
            catch (Exception) { continue; }
            if (!visited.Add(fullFolder)) continue;
            if (ImageComicDocument.DirectoryContainsImages(folder))
            {
                results.Add(folder);
                continue;
            }
            results.AddRange(SafeEnumerateFiles(folder)
                .Where(path => ComicFileTypes.IsPdf(path) || ComicFileTypes.IsArchive(path))
                .OrderBy(path => path, NaturalStringComparer.Instance)
                .Take(limit - results.Count));
            foreach (var child in SafeEnumerateDirectories(folder)
                         .OrderBy(path => path, NaturalStringComparer.Instance))
            {
                pending.Enqueue(child);
            }
        }
        return results.ToArray();
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        try { return Directory.EnumerateDirectories(path).ToArray(); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string path)
    {
        try { return Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly).ToArray(); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static CoverCacheKey GetCoverCacheKey(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!Directory.Exists(fullPath))
        {
            var file = new FileInfo(fullPath);
            return new CoverCacheKey(fullPath, file.Length, file.LastWriteTimeUtc);
        }

        var images = SafeEnumerateFiles(fullPath).Where(ComicFileTypes.IsImage).ToArray();
        var length = images.Sum(image => new FileInfo(image).Length);
        var lastWrite = images.Select(File.GetLastWriteTimeUtc)
            .DefaultIfEmpty(Directory.GetLastWriteTimeUtc(fullPath)).Max();
        return new CoverCacheKey(fullPath, length, lastWrite);
    }

    private readonly record struct CoverCacheKey(string Path, long Length, DateTime LastWriteTimeUtc);

    private sealed record CoverCacheEntry(BitmapSource? Image)
    {
        public long SizeBytes => Image is null
            ? 1024
            : Math.Max(1024, (long)Image.PixelWidth * Image.PixelHeight * 4);
    }
}
