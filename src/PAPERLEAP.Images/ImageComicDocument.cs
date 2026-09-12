using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PAPERLEAP.Domain;
using PAPERLEAP.Rendering;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;

namespace PAPERLEAP.Rendering.Images;

public sealed class ImageComicDocument : IPagedDocument
{
    private const int MaxFullPageDimension = 12_288;
    private const int MaxVirtualPageDimension = 262_144;
    private const long MaxRenderPixels = 36_000_000;
    private const long MaxArchiveEntryBytes = 512L * 1024 * 1024;
    private const int MaxPageCount = 100_000;
    private const int MetadataYieldDelayMilliseconds = 8;
    private readonly object _documentGate = new();
    private readonly string[]? _imageFiles;
    private readonly FileStream? _archiveStream;
    private readonly ZipArchive? _archive;
    private readonly ZipArchiveEntry[]? _archiveEntries;
    private readonly IArchive? _sevenZipArchive;
    private readonly IArchiveEntry[]? _sevenZipEntries;
    private readonly PageMetadata[] _pages;
    private readonly bool[] _pageMetadataLoaded;
    private int _renderWaiters;
    private bool _disposed;

    private ImageComicDocument(string path, string[] imageFiles)
    {
        FilePath = path;
        _imageFiles = imageFiles;
        Snapshot = BuildInitialSnapshot(path, imageFiles.Length, out _pages, out _pageMetadataLoaded);
    }

    private ImageComicDocument(string archivePath, FileStream archiveStream, ZipArchive archive,
        ZipArchiveEntry[] archiveEntries)
    {
        FilePath = archivePath;
        _archiveStream = archiveStream;
        _archive = archive;
        _archiveEntries = archiveEntries;
        Snapshot = BuildInitialSnapshot(archivePath, archiveEntries.Length, out _pages,
            out _pageMetadataLoaded);
    }

    private ImageComicDocument(string archivePath, IArchive archive, IArchiveEntry[] archiveEntries)
    {
        FilePath = archivePath;
        _sevenZipArchive = archive;
        _sevenZipEntries = archiveEntries;
        Snapshot = BuildInitialSnapshot(archivePath, archiveEntries.Length, out _pages,
            out _pageMetadataLoaded);
    }

    public string FilePath { get; }

    public DocumentSnapshot Snapshot { get; }

    public int PageCount => Snapshot.PageCount;

    public static bool DirectoryContainsImages(string directoryPath)
    {
        try
        {
            return Directory.EnumerateFiles(directoryPath, "*", SearchOption.TopDirectoryOnly)
                .Any(ComicFileTypes.IsImage);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static ImageComicDocument Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);

        if (Directory.Exists(fullPath))
        {
            var images = Directory.EnumerateFiles(fullPath, "*", SearchOption.TopDirectoryOnly)
                .Where(ComicFileTypes.IsImage)
                .OrderBy(image => Path.GetFileName(image), NaturalStringComparer.Instance)
                .ToArray();
            ValidatePageCount(images.Length);
            return new ImageComicDocument(fullPath, images);
        }

        if (ComicFileTypes.IsImage(fullPath))
        {
            if (!File.Exists(fullPath)) throw new FileNotFoundException("找不到图片文件。", fullPath);
            return new ImageComicDocument(fullPath, [fullPath]);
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
            stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.RandomAccess);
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
        lock (_documentGate)
        {
            ThrowIfDisposed();
            return GetOrLoadPageSizeLocked(pageIndex);
        }
    }

    public Task WarmPageMetadataAsync(int startPageIndex, CancellationToken cancellationToken)
    {
        var firstPage = Math.Clamp(startPageIndex, 0, PageCount);
        return Task.Run(async () =>
        {
            for (var pageIndex = firstPage; pageIndex < PageCount; pageIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                while (Volatile.Read(ref _renderWaiters) > 0)
                {
                    await Task.Delay(MetadataYieldDelayMilliseconds, cancellationToken)
                        .ConfigureAwait(false);
                }

                lock (_documentGate)
                {
                    ThrowIfDisposed();
                    try
                    {
                        _ = GetOrLoadPageSizeLocked(pageIndex);
                    }
                    catch (InvalidDataException)
                    {
                        // Keep the cover-sized placeholder. Foreground navigation retries
                        // and reports the page-specific decode error to the user.
                    }
                }

                await Task.Delay(MetadataYieldDelayMilliseconds, cancellationToken)
                    .ConfigureAwait(false);
            }
        }, cancellationToken);
    }

    public Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidatePage(request.PageIndex);
        request.Region.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        Interlocked.Increment(ref _renderWaiters);
        try
        {
            lock (_documentGate)
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                var pageSize = GetOrLoadPageSizeLocked(request.PageIndex);
                using var stream = OpenPageStream(request.PageIndex);
                return Task.FromResult(RenderCore(stream, pageSize, request, cancellationToken));
            }
        }
        finally
        {
            Interlocked.Decrement(ref _renderWaiters);
        }
    }

    public void Dispose()
    {
        lock (_documentGate)
        {
            if (_disposed) return;
            _archive?.Dispose();
            _archiveStream?.Dispose();
            _sevenZipArchive?.Dispose();
            _disposed = true;
        }
    }

    private DocumentSnapshot BuildInitialSnapshot(string path, int pageCount,
        out PageMetadata[] pages, out bool[] pageMetadataLoaded)
    {
        pages = new PageMetadata[pageCount];
        pageMetadataLoaded = new bool[pageCount];
        using (var stream = OpenPageStream(0))
        {
            pages[0] = new PageMetadata(0, ReadImageSize(stream, 0));
            pageMetadataLoaded[0] = true;
        }
        for (var pageIndex = 1; pageIndex < pageCount; pageIndex++)
        {
            pages[pageIndex] = new PageMetadata(pageIndex, pages[0].Size);
        }

        if (Directory.Exists(path))
        {
            var files = _imageFiles!;
            var length = files.Sum(file => new FileInfo(file).Length);
            var lastWrite = files.Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(
                Directory.GetLastWriteTimeUtc(path)).Max();
            return new DocumentSnapshot(path, length, lastWrite, pages);
        }

        var file = new FileInfo(path);
        return new DocumentSnapshot(path, file.Length, file.LastWriteTimeUtc, pages);
    }

    private PageSize GetOrLoadPageSizeLocked(int pageIndex)
    {
        if (_pageMetadataLoaded[pageIndex]) return _pages[pageIndex].Size;
        using var stream = OpenPageStream(pageIndex);
        var size = ReadImageSize(stream, pageIndex);
        _pages[pageIndex] = new PageMetadata(pageIndex, size);
        _pageMetadataLoaded[pageIndex] = true;
        return size;
    }

    private Stream OpenPageStream(int pageIndex)
    {
        if (_imageFiles is not null)
        {
            return new FileStream(_imageFiles[pageIndex], FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.SequentialScan);
        }

        // WIC expects a seekable stream for reliable metadata reads. Zip entry streams
        // are forward-only, so materialize just the requested page (never the whole book).
        if (_archiveEntries is not null)
        {
            var zipEntry = _archiveEntries[pageIndex];
            using var compressedStream = zipEntry.Open();
            return MaterializeEntry(compressedStream, zipEntry.Length, zipEntry.FullName);
        }

        var entry = _sevenZipEntries![pageIndex];
        using var entryStream = entry.OpenEntryStream();
        return MaterializeEntry(entryStream, entry.Size, entry.Key ?? $"第 {pageIndex + 1} 页");
    }

    private static MemoryStream MaterializeEntry(Stream entryStream, long entryLength, string entryName)
    {
        var pageStream = new MemoryStream((int)Math.Min(entryLength, int.MaxValue));
        entryStream.CopyTo(pageStream);
        if (pageStream.Length > MaxArchiveEntryBytes)
        {
            pageStream.Dispose();
            throw new InvalidDataException($"压缩包中的图片“{entryName}”超过 512 MB 限制。");
        }
        pageStream.Position = 0;
        return pageStream;
    }

    private static PageSize ReadImageSize(Stream stream, int pageIndex)
    {
        try
        {
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation,
                BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0)
            {
                throw new InvalidDataException();
            }

            return new PageSize(frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new InvalidDataException($"无法读取第 {pageIndex + 1} 张图片。", exception);
        }
    }

    private static RenderedPage RenderCore(Stream stream, PageSize pageSize, RenderRequest request,
        CancellationToken cancellationToken)
    {
        var maxVirtualWidth = request.Region.IsFull ? MaxFullPageDimension : MaxVirtualPageDimension;
        var fullWidth = Math.Clamp(request.TargetPixelWidth, 128, maxVirtualWidth);
        var fullHeight = Math.Clamp(
            (int)Math.Ceiling(fullWidth * pageSize.Height / Math.Max(pageSize.Width, 1)),
            1,
            MaxVirtualPageDimension);
        var outputWidth = Math.Max(1, (int)Math.Ceiling(fullWidth * request.Region.Width));
        var outputHeight = Math.Max(1, (int)Math.Ceiling(fullHeight * request.Region.Height));
        var pixelCount = (long)outputWidth * outputHeight;
        if (pixelCount > MaxRenderPixels)
        {
            var scale = Math.Sqrt(MaxRenderPixels / (double)pixelCount);
            fullWidth = Math.Max(1, (int)(fullWidth * scale));
            fullHeight = Math.Max(1, (int)(fullHeight * scale));
            outputWidth = Math.Max(1, (int)Math.Ceiling(fullWidth * request.Region.Width));
            outputHeight = Math.Max(1, (int)Math.Ceiling(fullHeight * request.Region.Height));
        }

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
        bitmap.DecodePixelWidth = fullWidth;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        cancellationToken.ThrowIfCancellationRequested();

        BitmapSource scaled = bitmap;
        if (bitmap.PixelWidth != fullWidth || bitmap.PixelHeight != fullHeight)
        {
            scaled = new TransformedBitmap(bitmap, new ScaleTransform(
                fullWidth / (double)bitmap.PixelWidth,
                fullHeight / (double)bitmap.PixelHeight));
            scaled.Freeze();
        }

        var cropX = Math.Clamp((int)Math.Round(fullWidth * request.Region.X), 0, fullWidth - 1);
        var cropY = Math.Clamp((int)Math.Round(fullHeight * request.Region.Y), 0, fullHeight - 1);
        outputWidth = Math.Min(outputWidth, fullWidth - cropX);
        outputHeight = Math.Min(outputHeight, fullHeight - cropY);
        if (cropX != 0 || cropY != 0 || outputWidth != fullWidth || outputHeight != fullHeight)
        {
            scaled = new CroppedBitmap(scaled, new Int32Rect(cropX, cropY, outputWidth, outputHeight));
            scaled.Freeze();
        }

        if (scaled.Format != PixelFormats.Bgra32)
        {
            scaled = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            scaled.Freeze();
        }

        var stride = checked(outputWidth * 4);
        var pixels = GC.AllocateUninitializedArray<byte>(checked(stride * outputHeight));
        scaled.CopyPixels(pixels, stride, 0);
        cancellationToken.ThrowIfCancellationRequested();
        return new RenderedPage(outputWidth, outputHeight, stride, pixels);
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

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
