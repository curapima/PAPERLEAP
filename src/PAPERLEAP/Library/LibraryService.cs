using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using PAPERLEAP.Domain;
using PAPERLEAP.Rendering;
using PAPERLEAP.Rendering.Images;

namespace PAPERLEAP.Library;

public sealed class LibraryService
{
    private const long CoverCacheBudgetBytes = 96L * 1024 * 1024;
    private const long DiskCoverBudgetBytes = 256L * 1024 * 1024;
    private const int CoverWidth = 360;
    private readonly string _settingsPath;
    private readonly string _diskCoverDirectory;
    private readonly ByteBudgetLruCache<CoverCacheKey, CoverCacheEntry> _coverCache =
        new(CoverCacheBudgetBytes, entry => entry.SizeBytes);
    private readonly ConcurrentDictionary<CoverCacheKey, Lazy<Task<CoverCacheEntry>>> _coverLoads = new();
    private readonly object _diskIndexGate = new();
    private readonly Dictionary<string, (long Length, long LastWriteTicks)> _diskIndex =
        new(StringComparer.OrdinalIgnoreCase);
    private long _diskTrackedBytes;
    private bool _diskIndexInitialized;

    public LibraryService()
        : this(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PAPERLEAP", "libraries.json"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PAPERLEAP", "cover-cache"))
    {
    }

    public LibraryService(string settingsPath, string diskCoverDirectory)
    {
        _settingsPath = settingsPath;
        _diskCoverDirectory = diskCoverDirectory;
    }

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
        // Single OS directory enumeration pass collects subdirectories, supported book files,
        // and detects whether the folder itself contains images.
        var hasImages = false;
        var directories = new List<string>();
        var books = new List<string>();
        try
        {
            foreach (var entry in new DirectoryInfo(folderPath).EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
            {
                if ((entry.Attributes & FileAttributes.Directory) != 0)
                {
                    directories.Add(entry.FullName);
                }
                else
                {
                    var name = entry.Name;
                    if (!hasImages && ComicFileTypes.IsImage(name))
                    {
                        hasImages = true;
                    }
                    else if (ComicFileTypes.IsPdf(name) || ComicFileTypes.IsArchive(name))
                    {
                        books.Add(entry.FullName);
                    }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        directories.Sort(NaturalStringComparer.Instance);
        books.Sort(NaturalStringComparer.Instance);

        var result = new LibraryItemViewModel[(hasImages ? 1 : 0) + directories.Count + books.Count];
        var index = 0;
        if (hasImages)
        {
            result[index++] = CreateImageFolderBookItem(folderPath);
        }

        foreach (var dir in directories)
        {
            result[index++] = CreateFolderItem(dir, isRoot: false);
        }

        foreach (var book in books)
        {
            result[index++] = CreateBookItem(book);
        }

        return result;
    }

    public string[] GetBooks(string folderPath)
    {
        var hasImages = false;
        var books = new List<string>();
        var directories = new List<string>();
        try
        {
            foreach (var entry in new DirectoryInfo(folderPath).EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
            {
                if ((entry.Attributes & FileAttributes.Directory) != 0)
                {
                    directories.Add(entry.FullName);
                }
                else if (ComicFileTypes.IsPdf(entry.Name) || ComicFileTypes.IsArchive(entry.Name))
                {
                    books.Add(entry.FullName);
                }
                else if (!hasImages && ComicFileTypes.IsImage(entry.Name))
                {
                    hasImages = true;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        foreach (var dir in directories)
        {
            if (ImageComicDocument.DirectoryContainsImages(dir))
            {
                books.Add(dir);
            }
        }

        if (hasImages)
        {
            books.Add(folderPath);
        }

        books.Sort(NaturalStringComparer.Instance);
        return books.ToArray();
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
        IsRoot = isRoot,
        TypeLabel = isRoot ? path : "文件夹"
    };

    private async Task<BitmapSource?> GetCoverAsync(string bookPath, CancellationToken cancellationToken)
    {
        try
        {
            var key = await Task.Run(() => GetCoverCacheKey(bookPath), cancellationToken).ConfigureAwait(false);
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
            var loaded = await LoadCoverAsync(key, bookPath).ConfigureAwait(false);
            _coverCache.Set(key, loaded, CacheRetention.Normal);
            return loaded;
        }
        finally
        {
            _coverLoads.TryRemove(key, out _);
        }
    }

    private Task<CoverCacheEntry> LoadCoverAsync(CoverCacheKey key, string bookPath) => Task.Run(async () =>
    {
        var diskFileName = GetDiskCoverFileName(key);
        var diskPath = Path.Combine(_diskCoverDirectory, diskFileName);

        // 1. Persistent disk thumbnail hit (~0.2-0.4ms vs 50-500ms opening PDF/7Z/CBZ).
        if (TryLoadDiskCover(diskPath, out var diskBitmap))
        {
            return new CoverCacheEntry(diskBitmap);
        }

        try
        {
            // 2. Fast direct cover path for folders, single images, and ZIP/CBZ archives
            // (skips sorting all entries, full document initialization, and double reads).
            BitmapSource? cover = ImageComicDocument.TryLoadFastCover(bookPath, CoverWidth);
            if (cover is null)
            {
                using var document = ComicDocumentFactory.Open(bookPath);
                var rendered = await document.RenderAsync(
                    new RenderRequest(0, CoverWidth, PageRegion.Full, RenderPurpose.Thumbnail,
                        RenderPriority.Background), CancellationToken.None).ConfigureAwait(false);
                cover = WpfBitmapAdapter.ToBitmapSource(rendered);
            }

            if (cover is not null)
            {
                // Persist thumbnail off the critical path so cold cover display never waits for JPEG encode/disk I/O.
                _ = Task.Run(() => SaveDiskCoverBestEffort(diskFileName, diskPath, cover));
            }

            return new CoverCacheEntry(cover);
        }
        catch (Exception)
        {
            return new CoverCacheEntry(null);
        }
    });

    private static bool TryLoadDiskCover(string diskPath, out BitmapSource? bitmap)
    {
        bitmap = null;
        try
        {
            if (!File.Exists(diskPath)) return false;
            using var stream = new FileStream(
                diskPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 16 * 1024,
                FileOptions.SequentialScan);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            bitmap = image;
            return true;
        }
        catch (Exception)
        {
            try { if (File.Exists(diskPath)) File.Delete(diskPath); } catch (IOException) { }
            return false;
        }
    }

    private void SaveDiskCoverBestEffort(string fileName, string diskPath, BitmapSource cover)
    {
        try
        {
            Directory.CreateDirectory(_diskCoverDirectory);
            var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
            encoder.Frames.Add(BitmapFrame.Create(cover));
            using var ms = new MemoryStream(16 * 1024);
            encoder.Save(ms);
            var bytes = ms.TryGetBuffer(out var seg) && seg.Offset == 0
                ? seg.AsSpan()
                : ms.ToArray().AsSpan();

            var temp = diskPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes);
                }

                File.Move(temp, diskPath, overwrite: true);
                RecordDiskCoverAndTrimIfNeeded(fileName, bytes.Length, DateTime.UtcNow.Ticks);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); } catch (IOException) { }
                }
            }
        }
        catch (Exception)
        {
            // Persistent cover cache is purely opportunistic.
        }
    }

    private void RecordDiskCoverAndTrimIfNeeded(string fileName, long length, long nowTicks)
    {
        List<string>? toDelete = null;
        lock (_diskIndexGate)
        {
            if (!_diskIndexInitialized)
            {
                _diskIndexInitialized = true;
                _diskTrackedBytes = 0;
                try
                {
                    foreach (var info in new DirectoryInfo(_diskCoverDirectory).EnumerateFiles("*.jpg", SearchOption.TopDirectoryOnly))
                    {
                        _diskIndex[info.Name] = (info.Length, info.LastWriteTimeUtc.Ticks);
                        _diskTrackedBytes += info.Length;
                    }
                }
                catch (IOException) { }
            }

            if (_diskIndex.TryGetValue(fileName, out var existing))
            {
                _diskTrackedBytes -= existing.Length;
            }

            _diskIndex[fileName] = (length, nowTicks);
            _diskTrackedBytes += length;

            if (_diskTrackedBytes <= DiskCoverBudgetBytes) return;

            toDelete = new List<string>();
            foreach (var (name, entry) in _diskIndex.OrderBy(p => p.Value.LastWriteTicks).ToArray())
            {
                if (_diskTrackedBytes <= DiskCoverBudgetBytes) break;
                _diskIndex.Remove(name);
                _diskTrackedBytes -= entry.Length;
                toDelete.Add(name);
            }
        }

        foreach (var name in toDelete)
        {
            try { File.Delete(Path.Combine(_diskCoverDirectory, name)); } catch (IOException) { }
        }
    }

    private static string GetDiskCoverFileName(CoverCacheKey key)
    {
        var payload = $"{key.Path.ToUpperInvariant()}\n{key.Length}\n{key.LastWriteTimeUtc.Ticks}\nv1";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))) + ".jpg";
    }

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

            var hasImages = false;
            var bookFiles = new List<string>();
            var subDirs = new List<string>();
            try
            {
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
                {
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        subDirs.Add(entry.FullName);
                    }
                    else if (!hasImages && ComicFileTypes.IsImage(entry.Name))
                    {
                        hasImages = true;
                        break;
                    }
                    else if (ComicFileTypes.IsPdf(entry.Name) || ComicFileTypes.IsArchive(entry.Name))
                    {
                        bookFiles.Add(entry.FullName);
                    }
                }
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            if (hasImages)
            {
                results.Add(folder);
                continue;
            }

            if (bookFiles.Count > 0)
            {
                bookFiles.Sort(NaturalStringComparer.Instance);
                for (var i = 0; i < bookFiles.Count && results.Count < limit; i++)
                {
                    results.Add(bookFiles[i]);
                }
            }

            if (results.Count < limit && subDirs.Count > 0)
            {
                subDirs.Sort(NaturalStringComparer.Instance);
                foreach (var child in subDirs)
                {
                    pending.Enqueue(child);
                }
            }
        }

        return results.ToArray();
    }

    private static CoverCacheKey GetCoverCacheKey(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!Directory.Exists(fullPath))
        {
            var file = new FileInfo(fullPath);
            return new CoverCacheKey(fullPath, file.Length, file.LastWriteTimeUtc);
        }

        // Key image folders by their first natural-order cover image using a single OS enumeration
        // pass instead of invoking FileInfo + GetLastWriteTimeUtc 2*N times for every page.
        FileInfo? coverImage = null;
        try
        {
            foreach (var info in new DirectoryInfo(fullPath).EnumerateFiles("*", SearchOption.TopDirectoryOnly))
            {
                if (!ComicFileTypes.IsImage(info.Name)) continue;
                if (coverImage is null || NaturalStringComparer.Instance.Compare(info.Name, coverImage.Name) < 0)
                {
                    coverImage = info;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return coverImage is not null
            ? new CoverCacheKey(coverImage.FullName, coverImage.Length, coverImage.LastWriteTimeUtc)
            : new CoverCacheKey(fullPath, 0, Directory.GetLastWriteTimeUtc(fullPath));
    }

    private readonly record struct CoverCacheKey(string Path, long Length, DateTime LastWriteTimeUtc);

    private sealed record CoverCacheEntry(BitmapSource? Image)
    {
        public long SizeBytes => Image is null
            ? 1024
            : Math.Max(1024, (long)Image.PixelWidth * Image.PixelHeight * 4);
    }
}
