using Android.Graphics;
using PAPERLEAP.Domain;

namespace Paperleap.Mobile;

internal sealed class DecodedPage(Bitmap bitmap, PageEdges edges) : IDisposable
{
    public Bitmap Bitmap { get; } = bitmap;
    public PageEdges Edges { get; } = edges;
    public long ByteCount => Bitmap.ByteCount;

    public static DecodedPage FromBitmap(Bitmap bitmap)
    {
        PageEdges edges = default;
        try
        {
            int height = bitmap.Height;
            edges = PageEdges.Measure(bitmap.Width, height,
                (pixels, x, count) => bitmap.GetPixels(pixels, 0, count, x, 0, count, height));
        }
        catch (Java.Lang.IllegalStateException)
        {
            // Hardware-backed bitmaps can still be drawn when pixel access is unavailable.
        }
        return new DecodedPage(bitmap, edges);
    }

    public void Dispose() => Bitmap.Dispose();
}

internal readonly record struct RenderRequest(int First, int Second, int Width, int Height)
{
    public static RenderRequest For(PageSpread spread, int width, int height)
    {
        var pages = spread.VisualPages;
        return new(pages[0], pages.Count == 2 ? pages[1] : -1, Math.Max(1, width / pages.Count), height);
    }
}

// A single worker at a time owns a local document (including PdfRenderer), plus at most
// one speculative spread. A returned frame transfers ownership to the UI thread.
internal sealed class ReaderBuffer
{
    public const int PrefetchBytes = 32 * 1024 * 1024;
    private readonly IBook _book;
    private readonly OnlineReader<DecodedPage>? _online;
    public bool IsOnline => _online != null;
    public event Action? NeighborReady;
    private readonly SemaphoreSlim _lane = new(1, 1);
    private readonly object _localPeekGate = new();
    private RenderRequest _prepared;
    private PageImage<DecodedPage>[]? _preparedPages;

    public ReaderBuffer(IBook book)
    {
        _book = book;
        _online = (book as OnlineBook)?.CreateReader(() => NeighborReady?.Invoke());
    }

    public Task<PageImage<DecodedPage>[]> NavigateAsync(ReadingWindow view, CancellationToken token)
    {
        // Online cached hits complete synchronously on the caller's thread with zero thread-pool hop.
        if (_online != null) return _online.NavigateAsync(view);
        var request = RenderRequest.For(view.Current, view.Width, view.Height);
        lock (_localPeekGate)
        {
            if (_prepared == request && _preparedPages is { } cached)
            {
                _preparedPages = null;
                return Task.FromResult(cached);
            }
        }
        return RenderLocalAsync(request, false, token)!;
    }

    public bool TryPeek(PageSpread spread, int width, int height, out PageImage<DecodedPage>[] pages)
    {
        if (_online != null) return _online.TryPeek(spread, width, height, out pages);
        var request = RenderRequest.For(spread, width, height);
        lock (_localPeekGate)
        {
            if (_prepared == request && _preparedPages is { } cached)
            {
                pages = new PageImage<DecodedPage>[cached.Length];
                for (int i = 0; i < cached.Length; i++) pages[i] = cached[i].Share();
                return true;
            }
        }
        pages = [];
        return false;
    }

    public Task PrefetchLocalAsync(RenderRequest request, CancellationToken token) =>
        RenderLocalAsync(request, true, token);

    private Task<PageImage<DecodedPage>[]?> RenderLocalAsync(RenderRequest request, bool prefetch, CancellationToken token) =>
        Task.Run(async () =>
        {
            await _lane.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!prefetch)
                {
                    lock (_localPeekGate)
                    {
                        if (_prepared == request && _preparedPages is { } cached)
                        {
                            _preparedPages = null;
                            return cached;
                        }
                    }
                }

                PageImage<DecodedPage>[]? oldPrepared;
                lock (_localPeekGate)
                {
                    oldPrepared = _preparedPages;
                    _preparedPages = null;
                }
                Release(oldPrepared);

                PageImage<DecodedPage>[]? result = new PageImage<DecodedPage>[request.Second < 0 ? 1 : 2];
                try
                {
                    for (var i = 0; i < result.Length; i++)
                    {
                        var page = i == 0 ? request.First : request.Second;
                        var bitmap = await _book.RenderAsync(page, request.Width, request.Height, token)
                            .ConfigureAwait(false);
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            result[i] = new PageImage<DecodedPage>(DecodedPage.FromBitmap(bitmap));
                        }
                        catch
                        {
                            bitmap.Dispose();
                            throw;
                        }
                    }

                    if (prefetch)
                    {
                        if (result.Sum(page => page.Value.ByteCount) <= PrefetchBytes)
                        {
                            lock (_localPeekGate)
                            {
                                _prepared = request;
                                _preparedPages = result;
                            }
                            result = null;
                            NeighborReady?.Invoke();
                        }
                        return null;
                    }
                    var visible = result;
                    result = null;
                    return visible;
                }
                finally
                {
                    Release(result);
                }
            }
            finally
            {
                _lane.Release();
            }
        }, token);

    public Task CloseAsync()
    {
        NeighborReady = null;
        _online?.Dispose();
        return CloseBookAsync();
    }

    private Task CloseBookAsync() => Task.Run(async () =>
    {
        await _lane.WaitAsync().ConfigureAwait(false);
        try
        {
            PageImage<DecodedPage>[]? old;
            lock (_localPeekGate)
            {
                old = _preparedPages;
                _preparedPages = null;
            }
            Release(old);
            _book.Dispose();
        }
        finally
        {
            _lane.Release();
        }
    });

    public static void Release(IDisposable[]? pages)
    {
        if (pages is null) return;
        foreach (var page in pages) page?.Dispose();
    }
}
