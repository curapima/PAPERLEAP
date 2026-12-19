using System.Runtime.InteropServices;
using PAPERLEAP.Domain;
using PDFiumCore;

namespace PAPERLEAP.Rendering.Pdfium;

public sealed class PdfiumDocument : IPagedDocument
{
    private const int MaxFullPageDimension = 12_288;
    private const int MaxVirtualPageDimension = 262_144;
    private const long MaxRenderPixels = 36_000_000;
    private const int PdfRenderAnnotations = 0x01;
    private const int MetadataBatchSize = 32;
    private const int MetadataYieldDelayMilliseconds = 4;
    private readonly object _documentGate = PdfiumRuntime.SyncRoot;
    private readonly FpdfDocumentT _document;
    private readonly PageMetadata[] _pages;
    private readonly bool[] _pageMetadataLoaded;
    private FpdfPageT? _cachedPage;
    private int _cachedPageIndex = -1;
    private int _renderWaiters;
    private int _loadedPageMetadataCount;
    private bool _disposed;

    private PdfiumDocument(string filePath, FpdfDocumentT document)
    {
        FilePath = filePath;
        _document = document;
        Snapshot = BuildInitialSnapshot(filePath, out _pages, out _pageMetadataLoaded);
    }

    public string FilePath { get; }

    public DocumentSnapshot Snapshot { get; }

    public int PageCount => Snapshot.PageCount;

    public int LoadedPageMetadataCount => Volatile.Read(ref _loadedPageMetadataCount);

    // PDFium serializes on a process-global SyncRoot, so opening a second document handle
    // cannot increase parallelism and only doubles open latency and document RAM.
    public bool SupportsIsolatedPrefetchHandle => false;

    public static PdfiumDocument Open(string filePath, string? password = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        lock (PdfiumRuntime.SyncRoot)
        {
            PdfiumRuntime.EnsureInitialized();
            var fullPath = Path.GetFullPath(filePath);
            var document = fpdfview.FPDF_LoadDocument(fullPath, password!);
            if (document is null)
            {
                var error = fpdfview.FPDF_GetLastError();
                throw new InvalidDataException($"PDFium 无法打开该文件，错误码：{error}。");
            }

            try
            {
                var result = new PdfiumDocument(fullPath, document);
                PdfiumRuntime.RetainDocument();
                return result;
            }
            catch
            {
                fpdfview.FPDF_CloseDocument(document);
                throw;
            }
        }
    }

    public Task<RenderedPage> RenderAsync(RenderRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidatePage(request.PageIndex);
        request.Region.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        // The scheduler owns the background worker. Keeping this method synchronous avoids
        // creating a blocked ThreadPool work item for every request waiting on the document lock.
        var page = RenderCore(request, cancellationToken);
        if (request.EnhanceMonochrome)
        {
            // Only touch the private output buffer, after releasing PDFium's global lock.
            MonochromeEnhancer.Apply(page.Pixels, page.Width, page.Height, page.Stride, false, cancellationToken);
        }

        return Task.FromResult(page);
    }

    public PageSize GetPageSize(int pageIndex)
    {
        ValidatePage(pageIndex);
        if (Volatile.Read(ref _pageMetadataLoaded[pageIndex]))
        {
            return _pages[pageIndex].Size;
        }

        lock (_documentGate)
        {
            ThrowIfDisposed();
            return GetOrLoadPageSizeLocked(pageIndex);
        }
    }

    public Task WarmPageMetadataAsync(int startPageIndex, CancellationToken cancellationToken)
    {
        var firstPage = Math.Clamp(startPageIndex, 0, PageCount);
        if (firstPage >= PageCount) return Task.CompletedTask;

        return Task.Run(async () =>
        {
            var pageIndex = firstPage;
            while (pageIndex < PageCount)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Interactive rendering always wins access to the shared PDFium runtime.
                while (Volatile.Read(ref _renderWaiters) > 0)
                {
                    await Task.Delay(MetadataYieldDelayMilliseconds, cancellationToken)
                        .ConfigureAwait(false);
                }

                lock (_documentGate)
                {
                    ThrowIfDisposed();
                    for (var batch = 0; batch < MetadataBatchSize && pageIndex < PageCount; batch++, pageIndex++)
                    {
                        if (Volatile.Read(ref _renderWaiters) > 0)
                        {
                            break;
                        }

                        if (Volatile.Read(ref _pageMetadataLoaded[pageIndex]))
                        {
                            continue;
                        }

                        try
                        {
                            _ = GetOrLoadPageSizeLocked(pageIndex);
                        }
                        catch (InvalidDataException)
                        {
                            // Keep the cover-sized placeholder. If the user navigates here,
                            // the foreground path will retry and surface the page-specific error.
                        }
                    }
                }

                await Task.Yield();
            }
        }, cancellationToken);
    }

    public void Dispose()
    {
        lock (_documentGate)
        {
            if (_disposed)
            {
                return;
            }

            CloseCachedPageLocked();
            fpdfview.FPDF_CloseDocument(_document);
            _disposed = true;
            PdfiumRuntime.ReleaseDocument();
        }
    }

    private DocumentSnapshot BuildInitialSnapshot(
        string filePath,
        out PageMetadata[] pages,
        out bool[] pageMetadataLoaded)
    {
        var pageCount = fpdfview.FPDF_GetPageCount(_document);
        if (pageCount <= 0)
        {
            throw new InvalidDataException("PDF 没有可读取的页面。");
        }

        pages = new PageMetadata[pageCount];
        pageMetadataLoaded = new bool[pageCount];
        var firstPageSize = ReadPageSize(0);
        pages[0] = new PageMetadata(0, firstPageSize);
        Volatile.Write(ref pageMetadataLoaded[0], true);
        _loadedPageMetadataCount = 1;

        // Unread pages temporarily use the cover's aspect ratio. Their real size is filled
        // in on demand or by the low-priority progressive metadata pass.
        for (var pageIndex = 1; pageIndex < pageCount; pageIndex++)
        {
            pages[pageIndex] = new PageMetadata(pageIndex, firstPageSize);
        }

        var file = new FileInfo(filePath);
        return new DocumentSnapshot(filePath, file.Length, file.LastWriteTimeUtc, pages);
    }

    private RenderedPage RenderCore(RenderRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _renderWaiters);
        try
        {
            lock (_documentGate)
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();

                var page = LoadOrReusePageLocked(request.PageIndex);
                var pageSize = GetOrLoadPageSizeLocked(request.PageIndex);
                var maxVirtualWidth = request.Region.IsFull
                    ? MaxFullPageDimension
                    : MaxVirtualPageDimension;
                var fullWidth = Math.Clamp(request.TargetPixelWidth, 128, maxVirtualWidth);
                var fullHeight = Math.Clamp(
                    request.ResolvePixelHeight((int)Math.Ceiling(fullWidth * pageSize.Height / Math.Max(pageSize.Width, 1))),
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

                var stride = checked(outputWidth * 4);
                var bytes = GC.AllocateUninitializedArray<byte>(checked(stride * outputHeight));
                var bufferHandle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                try
                {
                    var bitmap = fpdfview.FPDFBitmapCreateEx(
                        outputWidth,
                        outputHeight,
                        (int)FPDFBitmapFormat.BGRA,
                        bufferHandle.AddrOfPinnedObject(),
                        stride) ?? throw new OutOfMemoryException("无法创建 PDF 页面位图。");
                    try
                    {
                        _ = fpdfview.FPDFBitmapFillRect(
                            bitmap,
                            0,
                            0,
                            outputWidth,
                            outputHeight,
                            request.BackgroundColor);

                        var startX = -(int)Math.Round(fullWidth * request.Region.X);
                        var startY = -(int)Math.Round(fullHeight * request.Region.Y);
                        var nativeFlags = request.Flags.HasFlag(RenderFlags.Annotations)
                            ? PdfRenderAnnotations
                            : 0;
                        fpdfview.FPDF_RenderPageBitmap(
                            bitmap,
                            page,
                            startX,
                            startY,
                            fullWidth,
                            fullHeight,
                            0,
                            nativeFlags);

                        cancellationToken.ThrowIfCancellationRequested();
                        return new RenderedPage(outputWidth, outputHeight, stride, bytes);
                    }
                    finally
                    {
                        fpdfview.FPDFBitmapDestroy(bitmap);
                    }
                }
                finally
                {
                    bufferHandle.Free();
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _renderWaiters);
        }
    }

    private FpdfPageT LoadOrReusePageLocked(int pageIndex)
    {
        if (_cachedPage is not null && _cachedPageIndex == pageIndex)
        {
            return _cachedPage;
        }

        CloseCachedPageLocked();
        var loaded = fpdfview.FPDF_LoadPage(_document, pageIndex)
            ?? throw new InvalidDataException($"无法读取第 {pageIndex + 1} 页。");
        _cachedPage = loaded;
        _cachedPageIndex = pageIndex;
        return loaded;
    }

    private void CloseCachedPageLocked()
    {
        if (_cachedPage is null)
        {
            return;
        }

        fpdfview.FPDF_ClosePage(_cachedPage);
        _cachedPage = null;
        _cachedPageIndex = -1;
    }

    private PageSize GetOrLoadPageSizeLocked(int pageIndex)
    {
        if (Volatile.Read(ref _pageMetadataLoaded[pageIndex]))
        {
            return _pages[pageIndex].Size;
        }

        var size = ReadPageSize(pageIndex);
        _pages[pageIndex] = new PageMetadata(pageIndex, size);
        Volatile.Write(ref _pageMetadataLoaded[pageIndex], true);
        Interlocked.Increment(ref _loadedPageMetadataCount);
        return size;
    }

    private PageSize ReadPageSize(int pageIndex)
    {
        double width = 0;
        double height = 0;
        if (fpdfview.FPDF_GetPageSizeByIndex(_document, pageIndex, ref width, ref height) == 0)
        {
            throw new InvalidDataException($"无法读取第 {pageIndex + 1} 页的元数据。");
        }

        return new PageSize(width, height);
    }

    private void ValidatePage(int pageIndex)
    {
        if ((uint)pageIndex >= (uint)PageCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageIndex));
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
