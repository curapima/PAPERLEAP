using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Windows.Media.Imaging;
using PAPERLEAP.Domain;
using PAPERLEAP.Rendering;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Readers;

namespace PAPERLEAP.Rendering.Images;

public sealed class ImageComicDocument : IPagedDocument
{
    private const long MaxArchiveEntryBytes = 512L * 1024 * 1024;
    private const int MaxPageCount = 100_000;
    private const long SevenZipRawCacheBudgetBytes = 256L * 1024 * 1024;
    private readonly object _archiveGate = new();
    private readonly string[]? _imageFiles;
    private readonly FileStream? _archiveStream;
    private readonly ZipArchive? _archive;
    private readonly ZipArchiveEntry[]? _archiveEntries;
    private readonly IArchive? _sevenZipArchive;
    private readonly IArchiveEntry[]? _sevenZipEntries;
    private readonly bool _sevenZipIsSolid;
    private readonly Dictionary<string, int>? _sevenZipKeyToPage;
    private readonly ByteBudgetLruCache<int, byte[]>? _sevenZipEntryCache;
    private IReader? _sevenZipReader;
    private readonly PageMetadata[] _pages;
    private readonly bool[] _pageMetadataLoaded;
    private int _renderWaiters;
    private int _disposed;

    private ImageComicDocument(string path, string[] imageFiles, long totalLength, DateTime lastWriteUtc)
    {
        FilePath = path;
        _imageFiles = imageFiles;
        _pages = new PageMetadata[imageFiles.Length];
        _pageMetadataLoaded = new bool[imageFiles.Length];
        Snapshot = BuildInitialSnapshot(path, imageFiles.Length, totalLength, lastWriteUtc);
    }

    private ImageComicDocument(
        string archivePath,
        FileStream archiveStream,
        ZipArchive archive,
        ZipArchiveEntry[] archiveEntries)
    {
        FilePath = archivePath;
        _archiveStream = archiveStream;
        _archive = archive;
        _archiveEntries = archiveEntries;
        _pages = new PageMetadata[archiveEntries.Length];
        _pageMetadataLoaded = new bool[archiveEntries.Length];
        var info = new FileInfo(archivePath);
        Snapshot = BuildInitialSnapshot(archivePath, archiveEntries.Length, info.Length, info.LastWriteTimeUtc);
    }

    private ImageComicDocument(string archivePath, IArchive archive, IArchiveEntry[] archiveEntries)
    {
        FilePath = archivePath;
        _sevenZipArchive = archive;
        _sevenZipEntries = archiveEntries;
        _sevenZipIsSolid = archive.IsSolid;
        _sevenZipEntryCache = new ByteBudgetLruCache<int, byte[]>(
            SevenZipRawCacheBudgetBytes,
            static bytes => bytes.LongLength);
        if (_sevenZipIsSolid)
        {
            _sevenZipKeyToPage = new Dictionary<string, int>(archiveEntries.Length, StringComparer.Ordinal);
            for (var i = 0; i < archiveEntries.Length; i++)
            {
                var key = archiveEntries[i].Key!.Replace('\\', '/');
                _sevenZipKeyToPage.TryAdd(key, i);
            }
        }

        _pages = new PageMetadata[archiveEntries.Length];
        _pageMetadataLoaded = new bool[archiveEntries.Length];
        var info = new FileInfo(archivePath);
        Snapshot = BuildInitialSnapshot(archivePath, archiveEntries.Length, info.Length, info.LastWriteTimeUtc);
    }

    public string FilePath { get; }

    public DocumentSnapshot Snapshot { get; }

    public int PageCount => Snapshot.PageCount;

    // Folders decode completely lock-free; ZIP and 7z serialize only entry extraction while
    // multi-core WIC/Skia image decoding runs in parallel outside the archive lock.
    public bool SupportsConcurrentRendering => true;

    public bool SupportsIsolatedPrefetchHandle => false;

    public static bool DirectoryContainsImages(string directoryPath)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(directoryPath, "*", SearchOption.TopDirectoryOnly))
            {
                if (ComicFileTypes.IsImage(file))
                {
                    return true;
                }
            }

            return false;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Fast path for library thumbnails: finds the first natural-order image in O(N) without
    /// sorting all paths or double-reading headers, then decodes directly at thumbnail width.
    /// </summary>
    public static BitmapSource? TryLoadFastCover(string path, int maxPixelWidth)
    {
        if (Directory.Exists(path))
        {
            string? firstImage = null;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly))
            {
                if (!ComicFileTypes.IsImage(file)) continue;
                if (firstImage is null || NaturalStringComparer.Instance.Compare(file, firstImage) < 0)
                {
                    firstImage = file;
                }
            }

            if (firstImage is null) return null;
            using var fileStream = new FileStream(
                firstImage,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 32 * 1024,
                FileOptions.SequentialScan);
            return FastImageDecoder.DecodeThumbnailStream(fileStream, maxPixelWidth);
        }

        if (ComicFileTypes.IsImage(path))
        {
            using var fileStream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 32 * 1024,
                FileOptions.SequentialScan);
            return FastImageDecoder.DecodeThumbnailStream(fileStream, maxPixelWidth);
        }

        if (ComicFileTypes.IsArchive(path) && !ComicFileTypes.IsSevenZip(path))
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.RandomAccess);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            ZipArchiveEntry? firstEntry = null;
            string? firstKey = null;
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name) || !ComicFileTypes.IsImage(entry.FullName)) continue;
                if (entry.Length > MaxArchiveEntryBytes) continue;
                var normalized = entry.FullName.Replace('\\', '/');
                if (firstKey is null || NaturalStringComparer.Instance.Compare(normalized, firstKey) < 0)
                {
                    firstKey = normalized;
                    firstEntry = entry;
                }
            }

            if (firstEntry is null) return null;
            using var entryStream = firstEntry.Open();
            using var materialized = MaterializeEntry(entryStream, firstEntry.Length, firstEntry.FullName);
            return FastImageDecoder.DecodeThumbnailStream(materialized, maxPixelWidth);
        }

        return null;
    }

    public static ImageComicDocument Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);

        if (Directory.Exists(fullPath))
        {
            // Single Win32 FindFirstFile/FindNextFile pass yields file names, lengths, and timestamps
            // together without calling FileInfo / GetLastWriteTimeUtc 2*N extra times.
            var dirInfo = new DirectoryInfo(fullPath);
            var files = new List<string>();
            long totalLength = 0;
            var lastWrite = dirInfo.LastWriteTimeUtc;
            foreach (var info in dirInfo.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
            {
                if (!ComicFileTypes.IsImage(info.Name)) continue;
                files.Add(info.FullName);
                totalLength += info.Length;
                if (info.LastWriteTimeUtc > lastWrite) lastWrite = info.LastWriteTimeUtc;
            }

            ValidatePageCount(files.Count);
            files.Sort(NaturalStringComparer.Instance);
            return new ImageComicDocument(fullPath, files.ToArray(), totalLength, lastWrite);
        }

        if (ComicFileTypes.IsImage(fullPath))
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists) throw new FileNotFoundException("找不到图片文件。", fullPath);
            return new ImageComicDocument(fullPath, [fullPath], info.Length, info.LastWriteTimeUtc);
        }

        if (!ComicFileTypes.IsArchive(fullPath))
        {
            throw new NotSupportedException("仅支持图片、图片文件夹以及 ZIP/CBZ/7Z 漫画包。");
        }

        if (ComicFileTypes.IsSevenZip(fullPath))
        {
            IArchive? sevenZipArchive = null;
            try
            {
                sevenZipArchive = SevenZipArchive.OpenArchive(fullPath);
                var entries = sevenZipArchive.Entries
                    .Where(entry => !entry.IsDirectory && entry.Key is not null &&
                                    ComicFileTypes.IsImage(entry.Key))
                    .OrderBy(entry => entry.Key!.Replace('\\', '/'), NaturalStringComparer.Instance)
                    .ToArray();
                ValidatePageCount(entries.Length);
                foreach (var entry in entries)
                {
                    if (entry.Size > MaxArchiveEntryBytes)
                    {
                        throw new InvalidDataException(
                            $"7z 压缩包中的图片“{entry.Key}”超过 512 MB 限制。");
                    }
                }

                var document = new ImageComicDocument(fullPath, sevenZipArchive, entries);
                sevenZipArchive = null;
                return document;
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidDataException("无法读取该 7z 漫画包，文件可能已损坏或已加密。", exception);
            }
            finally
            {
                sevenZipArchive?.Dispose();
            }
        }

        FileStream? stream = null;
        ZipArchive? archive = null;
        try
        {
            stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.RandomAccess);
            archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
            var entries = archive.Entries
                .Where(entry => !string.IsNullOrEmpty(entry.Name) && ComicFileTypes.IsImage(entry.FullName))
                .OrderBy(entry => entry.FullName.Replace('\\', '/'), NaturalStringComparer.Instance)
                .ToArray();
            ValidatePageCount(entries.Length);
            foreach (var entry in entries)
            {
                if (entry.Length > MaxArchiveEntryBytes)
                {
                    throw new InvalidDataException($"压缩包中的图片“{entry.FullName}”超过 512 MB 限制。");
                }
            }

            var document = new ImageComicDocument(fullPath, stream, archive, entries);
            stream = null;
            archive = null;
            return document;
        }
        finally
        {
            archive?.Dispose();
            stream?.Dispose();
        }
    }

    public PageSize GetPageSize(int pageIndex)
    {
        ValidatePage(pageIndex);
        ThrowIfDisposed();
        if (Volatile.Read(ref _pageMetadataLoaded[pageIndex]))
        {
            return _pages[pageIndex].Size;
        }

        if (_imageFiles is not null)
        {
            return LoadFolderPageSize(pageIndex);
        }

        lock (_archiveGate)
        {
            ThrowIfDisposed();
            return GetOrLoadArchivePageSizeLocked(pageIndex);
        }
    }

    public Task WarmPageMetadataAsync(int startPageIndex, CancellationToken cancellationToken)
    {
        var firstPage = Math.Clamp(startPageIndex, 0, PageCount);
        if (firstPage >= PageCount) return Task.CompletedTask;

        // Solid 7z archives populate metadata for free as pages stream sequentially.
        // Random-seeking through a solid block just for dimensions wastes O(N) LZMA work.
        if (_sevenZipArchive is not null && _sevenZipIsSolid)
        {
            return Task.CompletedTask;
        }

        if (_imageFiles is not null)
        {
            return WarmFolderMetadataAsync(firstPage, cancellationToken);
        }

        return WarmArchiveMetadataAsync(firstPage, cancellationToken);
    }

    public Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidatePage(request.PageIndex);
        request.Region.Validate();
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        Interlocked.Increment(ref _renderWaiters);
        try
        {
            // Folder images decode completely lock-free in parallel across all workers,
            // reading each file once (dimensions + pixels from the same open stream).
            if (_imageFiles is not null)
            {
                using var fileStream = new FileStream(
                    _imageFiles[request.PageIndex],
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 64 * 1024,
                    FileOptions.SequentialScan);
                var pageSize = EnsurePageSizeFromStream(fileStream, request.PageIndex);
                fileStream.Position = 0;
                return Task.FromResult(FastImageDecoder.DecodeWicStream(
                    fileStream, pageSize, request, cancellationToken));
            }

            // ZIP/CBZ entries rent pooled buffers to eliminate multi-MB LOH allocations per page;
            // entry extraction holds _archiveGate briefly while WIC/Skia decoding runs in parallel.
            if (_archiveEntries is not null)
            {
                byte[] rented;
                int length;
                lock (_archiveGate)
                {
                    ThrowIfDisposed();
                    cancellationToken.ThrowIfCancellationRequested();
                    rented = ExtractZipEntryPooledLocked(request.PageIndex, out length);
                }

                try
                {
                    using var memoryStream = new MemoryStream(rented, 0, length, writable: false);
                    var zipPageSize = EnsurePageSizeFromSpan(rented.AsSpan(0, length), memoryStream, request.PageIndex);
                    memoryStream.Position = 0;
                    return Task.FromResult(FastImageDecoder.DecodeWicStream(
                        memoryStream, zipPageSize, request, cancellationToken));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            // 7z archive extraction holds _archiveGate while image decoding runs in parallel outside.
            byte[] entryBytes;
            lock (_archiveGate)
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                entryBytes = ExtractSevenZipEntryBytesLocked(request.PageIndex);
            }

            using var sevenZipStream = new MemoryStream(entryBytes, writable: false);
            var sevenZipPageSize = EnsurePageSizeFromSpan(entryBytes, sevenZipStream, request.PageIndex);
            sevenZipStream.Position = 0;
            return Task.FromResult(FastImageDecoder.DecodeWicStream(
                sevenZipStream, sevenZipPageSize, request, cancellationToken));
        }
        finally
        {
            Interlocked.Decrement(ref _renderWaiters);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_archiveGate)
        {
            _sevenZipReader?.Dispose();
            _sevenZipReader = null;
            _sevenZipEntryCache?.Clear();
            _archive?.Dispose();
            _archiveStream?.Dispose();
            _sevenZipArchive?.Dispose();
        }
    }

    private DocumentSnapshot BuildInitialSnapshot(
        string path,
        int pageCount,
        long fileLength,
        DateTime lastWriteTimeUtc)
    {
        var firstSize = ReadInitialCoverSize();
        _pages[0] = new PageMetadata(0, firstSize);
        Volatile.Write(ref _pageMetadataLoaded[0], true);

        for (var pageIndex = 1; pageIndex < pageCount; pageIndex++)
        {
            if (!Volatile.Read(ref _pageMetadataLoaded[pageIndex]))
            {
                _pages[pageIndex] = new PageMetadata(pageIndex, firstSize);
            }
        }

        return new DocumentSnapshot(path, fileLength, lastWriteTimeUtc, _pages);
    }

    private PageSize ReadInitialCoverSize()
    {
        if (_imageFiles is not null)
        {
            return LoadFolderPageSize(0);
        }

        if (_archiveEntries is not null)
        {
            var entry = _archiveEntries[0];
            using var compressed = entry.Open();
            if (FastImageHeaderReader.TryReadDimensions(compressed, out var fast))
            {
                return fast;
            }

            using var fallback = OpenZipEntryMaterializedLocked(0);
            return FastImageDecoder.ReadDimensionsWithFallback(fallback, 0);
        }

        var bytes = ExtractSevenZipEntryBytesLocked(0);
        if (FastImageHeaderReader.TryReadDimensions(bytes, out var szFast))
        {
            return szFast;
        }

        using var ms = new MemoryStream(bytes, writable: false);
        return FastImageDecoder.ReadDimensionsWithFallback(ms, 0);
    }

    private PageSize LoadFolderPageSize(int pageIndex)
    {
        if (Volatile.Read(ref _pageMetadataLoaded[pageIndex]))
        {
            return _pages[pageIndex].Size;
        }

        var filePath = _imageFiles![pageIndex];
        PageSize size;
        if (!FastImageHeaderReader.TryReadDimensionsFromFile(filePath, out size))
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 16 * 1024,
                FileOptions.SequentialScan);
            size = FastImageDecoder.ReadDimensionsWithFallback(stream, pageIndex);
        }

        _pages[pageIndex] = new PageMetadata(pageIndex, size);
        Volatile.Write(ref _pageMetadataLoaded[pageIndex], true);
        return size;
    }

    private PageSize GetOrLoadArchivePageSizeLocked(int pageIndex)
    {
        if (Volatile.Read(ref _pageMetadataLoaded[pageIndex]))
        {
            return _pages[pageIndex].Size;
        }

        PageSize size;
        if (_archiveEntries is not null)
        {
            var entry = _archiveEntries[pageIndex];
            using (var forward = entry.Open())
            {
                if (FastImageHeaderReader.TryReadDimensions(forward, out size))
                {
                    _pages[pageIndex] = new PageMetadata(pageIndex, size);
                    Volatile.Write(ref _pageMetadataLoaded[pageIndex], true);
                    return size;
                }
            }

            using var full = OpenZipEntryMaterializedLocked(pageIndex);
            size = FastImageDecoder.ReadDimensionsWithFallback(full, pageIndex);
        }
        else
        {
            var bytes = ExtractSevenZipEntryBytesLocked(pageIndex);
            if (!FastImageHeaderReader.TryReadDimensions(bytes, out size))
            {
                using var ms = new MemoryStream(bytes, writable: false);
                size = FastImageDecoder.ReadDimensionsWithFallback(ms, pageIndex);
            }
        }

        _pages[pageIndex] = new PageMetadata(pageIndex, size);
        Volatile.Write(ref _pageMetadataLoaded[pageIndex], true);
        return size;
    }

    private PageSize EnsurePageSizeFromStream(Stream stream, int pageIndex)
    {
        if (Volatile.Read(ref _pageMetadataLoaded[pageIndex]))
        {
            return _pages[pageIndex].Size;
        }

        var size = FastImageDecoder.ReadDimensionsWithFallback(stream, pageIndex);
        _pages[pageIndex] = new PageMetadata(pageIndex, size);
        Volatile.Write(ref _pageMetadataLoaded[pageIndex], true);
        return size;
    }

    private PageSize EnsurePageSizeFromSpan(ReadOnlySpan<byte> bytes, MemoryStream stream, int pageIndex)
    {
        if (Volatile.Read(ref _pageMetadataLoaded[pageIndex]))
        {
            return _pages[pageIndex].Size;
        }

        if (!FastImageHeaderReader.TryReadDimensions(bytes, out var size))
        {
            size = FastImageDecoder.ReadDimensionsWithFallback(stream, pageIndex);
        }

        _pages[pageIndex] = new PageMetadata(pageIndex, size);
        Volatile.Write(ref _pageMetadataLoaded[pageIndex], true);
        return size;
    }

    private byte[] ExtractZipEntryPooledLocked(int pageIndex, out int length)
    {
        var zipEntry = _archiveEntries![pageIndex];
        if (zipEntry.Length > MaxArchiveEntryBytes)
        {
            throw new InvalidDataException($"压缩包中的图片“{zipEntry.FullName}”超过 512 MB 限制。");
        }

        using var compressedStream = zipEntry.Open();
        if (zipEntry.Length > 0 && zipEntry.Length <= int.MaxValue)
        {
            var expected = (int)zipEntry.Length;
            var rented = ArrayPool<byte>.Shared.Rent(expected);
            try
            {
                var offset = 0;
                while (offset < expected)
                {
                    var read = compressedStream.Read(rented, offset, expected - offset);
                    if (read <= 0) break;
                    offset += read;
                }

                if (offset == expected)
                {
                    var extra = compressedStream.ReadByte();
                    if (extra < 0)
                    {
                        length = expected;
                        return rented;
                    }

                    // Declared size was smaller than actual stream: grow with MemoryStream.
                    using var overflow = new MemoryStream(expected + 4096);
                    overflow.Write(rented, 0, expected);
                    overflow.WriteByte((byte)extra);
                    compressedStream.CopyTo(overflow);
                    if (overflow.Length > MaxArchiveEntryBytes)
                    {
                        throw new InvalidDataException($"压缩包中的图片“{zipEntry.FullName}”超过 512 MB 限制。");
                    }

                    ArrayPool<byte>.Shared.Return(rented);
                    length = (int)overflow.Length;
                    rented = ArrayPool<byte>.Shared.Rent(length);
                    overflow.Position = 0;
                    overflow.ReadExactly(rented, 0, length);
                    return rented;
                }

                length = offset;
                return rented;
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(rented);
                throw;
            }
        }

        using var fallback = MaterializeEntry(compressedStream, zipEntry.Length, zipEntry.FullName);
        length = (int)fallback.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, length));
        try
        {
            if (length > 0)
            {
                fallback.ReadExactly(buffer, 0, length);
            }

            return buffer;
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    private byte[] ExtractSevenZipEntryBytesLocked(int pageIndex)
    {
        if (_sevenZipEntryCache!.TryGet(pageIndex, out var cached) && cached is not null)
        {
            return cached;
        }

        if (!_sevenZipIsSolid)
        {
            var entry = _sevenZipEntries![pageIndex];
            using var entryStream = entry.OpenEntryStream();
            var bytes = MaterializeBytes(entryStream, entry.Size, entry.Key ?? $"第 {pageIndex + 1} 页");
            _sevenZipEntryCache.Set(pageIndex, bytes, CacheRetention.Normal);
            return bytes;
        }

        // Single-pass streaming cursor over the solid 7z block: sequential reading becomes O(N) total
        // instead of O(N^2) repeated decompression from block offset 0.
        for (var pass = 0; pass < 2; pass++)
        {
            _sevenZipReader ??= _sevenZipArchive!.ExtractAllEntries();
            while (_sevenZipReader.MoveToNextEntry())
            {
                var current = _sevenZipReader.Entry;
                if (current.IsDirectory || current.Key is null) continue;
                var normalized = current.Key.Replace('\\', '/');
                if (!_sevenZipKeyToPage!.TryGetValue(normalized, out var currentPageIndex)) continue;

                using var stream = _sevenZipReader.OpenEntryStream();
                var bytes = MaterializeBytes(stream, current.Size, current.Key);
                _sevenZipEntryCache.Set(currentPageIndex, bytes, CacheRetention.Normal);

                if (!Volatile.Read(ref _pageMetadataLoaded[currentPageIndex])
                    && FastImageHeaderReader.TryReadDimensions(bytes, out var parsedSize))
                {
                    _pages[currentPageIndex] = new PageMetadata(currentPageIndex, parsedSize);
                    Volatile.Write(ref _pageMetadataLoaded[currentPageIndex], true);
                }

                if (currentPageIndex == pageIndex)
                {
                    return bytes;
                }
            }

            // Reached end of stream (e.g. backward jump to an evicted page): rewind cursor once.
            _sevenZipReader.Dispose();
            _sevenZipReader = null;
        }

        throw new InvalidDataException($"无法读取 7z 压缩包中的第 {pageIndex + 1} 张图片。");
    }

    private MemoryStream OpenZipEntryMaterializedLocked(int pageIndex)
    {
        var zipEntry = _archiveEntries![pageIndex];
        using var compressedStream = zipEntry.Open();
        return MaterializeEntry(compressedStream, zipEntry.Length, zipEntry.FullName);
    }

    private Task WarmFolderMetadataAsync(int firstPage, CancellationToken cancellationToken)
    {
        var nextIndex = firstPage - 1;
        var workerCount = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);
        return Task.Run(async () =>
        {
            var workers = Enumerable.Range(0, workerCount).Select(workerIndex => Task.Run(async () =>
            {
                _ = workerIndex;
                var processedSinceYield = 0;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref _disposed) != 0) return;

                    while (Volatile.Read(ref _renderWaiters) > 0)
                    {
                        await Task.Delay(4, cancellationToken).ConfigureAwait(false);
                    }

                    var pageIndex = Interlocked.Increment(ref nextIndex);
                    if (pageIndex >= PageCount) return;
                    if (Volatile.Read(ref _pageMetadataLoaded[pageIndex])) continue;

                    try
                    {
                        _ = LoadFolderPageSize(pageIndex);
                    }
                    catch (InvalidDataException)
                    {
                    }

                    if (++processedSinceYield >= 32)
                    {
                        processedSinceYield = 0;
                        await Task.Yield();
                    }
                }
            }, cancellationToken));

            await Task.WhenAll(workers).ConfigureAwait(false);
        }, cancellationToken);
    }

    private Task WarmArchiveMetadataAsync(int firstPage, CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            var pageIndex = firstPage;
            while (pageIndex < PageCount)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (Volatile.Read(ref _renderWaiters) > 0)
                {
                    await Task.Delay(4, cancellationToken).ConfigureAwait(false);
                }

                // Batch up to 16 fast header reads per lock acquisition, yielding immediately on foreground work.
                lock (_archiveGate)
                {
                    ThrowIfDisposed();
                    for (var batch = 0; batch < 16 && pageIndex < PageCount; batch++, pageIndex++)
                    {
                        if (Volatile.Read(ref _renderWaiters) > 0) break;
                        if (Volatile.Read(ref _pageMetadataLoaded[pageIndex])) continue;
                        try
                        {
                            _ = GetOrLoadArchivePageSizeLocked(pageIndex);
                        }
                        catch (InvalidDataException)
                        {
                        }
                    }
                }

                await Task.Yield();
            }
        }, cancellationToken);
    }

    private static MemoryStream MaterializeEntry(Stream entryStream, long entryLength, string entryName)
    {
        var capacity = entryLength > 0 && entryLength <= MaxArchiveEntryBytes
            ? (int)entryLength
            : 0;
        var pageStream = new MemoryStream(capacity);
        entryStream.CopyTo(pageStream);
        if (pageStream.Length > MaxArchiveEntryBytes)
        {
            pageStream.Dispose();
            throw new InvalidDataException($"压缩包中的图片“{entryName}”超过 512 MB 限制。");
        }

        pageStream.Position = 0;
        return pageStream;
    }

    private static byte[] MaterializeBytes(Stream entryStream, long entryLength, string entryName)
    {
        if (entryLength > MaxArchiveEntryBytes)
        {
            throw new InvalidDataException($"压缩包中的图片“{entryName}”超过 512 MB 限制。");
        }

        // Exact-size direct read avoids MemoryStream double-allocation and ToArray copy.
        if (entryLength > 0 && entryLength <= int.MaxValue)
        {
            var expected = (int)entryLength;
            var exact = GC.AllocateUninitializedArray<byte>(expected);
            var offset = 0;
            while (offset < expected)
            {
                var read = entryStream.Read(exact, offset, expected - offset);
                if (read <= 0) break;
                offset += read;
            }

            if (offset == expected)
            {
                // Verify stream didn't exceed declared length (zip-bomb guard).
                var extra = entryStream.ReadByte();
                if (extra < 0)
                {
                    return exact;
                }

                using var overflow = new MemoryStream(expected + 4096);
                overflow.Write(exact, 0, expected);
                overflow.WriteByte((byte)extra);
                entryStream.CopyTo(overflow);
                if (overflow.Length > MaxArchiveEntryBytes)
                {
                    throw new InvalidDataException($"压缩包中的图片“{entryName}”超过 512 MB 限制。");
                }

                return overflow.ToArray();
            }

            return exact.AsSpan(0, offset).ToArray();
        }

        using var ms = MaterializeEntry(entryStream, entryLength, entryName);
        return ms.TryGetBuffer(out var seg) && seg.Offset == 0 && seg.Count == seg.Array!.Length
            ? seg.Array
            : ms.ToArray();
    }

    private static void ValidatePageCount(int pageCount)
    {
        if (pageCount <= 0) throw new InvalidDataException("没有找到可读取的图片页面。");
        if (pageCount > MaxPageCount) throw new InvalidDataException("漫画页数超过 100,000 页限制。");
    }

    private void ValidatePage(int pageIndex)
    {
        if ((uint)pageIndex >= (uint)Snapshot.PageCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageIndex));
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
