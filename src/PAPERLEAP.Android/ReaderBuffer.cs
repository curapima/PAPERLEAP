using Android.Graphics;
using PAPERLEAP.Domain;

namespace Paperleap.Mobile;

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
internal sealed class ReaderBuffer(IBook book)
{
    public const int PrefetchBytes = 20 * 1024 * 1024;
    private readonly OnlineReader<Bitmap>? _online = (book as OnlineBook)?.CreateReader();
    public bool IsOnline => _online != null;
    private readonly SemaphoreSlim _lane = new(1, 1);
    private RenderRequest _prepared;
    private Bitmap[]? _bitmaps;

    public async Task<PageImage<Bitmap>[]> NavigateAsync(ReadingWindow view, CancellationToken token)
    {
        if (_online != null) return await _online.NavigateAsync(view).ConfigureAwait(false);
        var request = RenderRequest.For(view.Current, view.Width, view.Height);
        var pages = (await RenderLocalAsync(request, false, token).ConfigureAwait(false))!;
        return Array.ConvertAll(pages, bitmap => new PageImage<Bitmap>(bitmap));
    }

    public Task PrefetchLocalAsync(RenderRequest request, CancellationToken token) =>
        RenderLocalAsync(request, true, token);

    private Task<Bitmap[]?> RenderLocalAsync(RenderRequest request, bool prefetch, CancellationToken token) =>
        Task.Run(async () =>
        {
            await _lane.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!prefetch && _prepared == request && _bitmaps is { } cached)
                {
                    _bitmaps = null;
                    return cached;
                }

                Release(_bitmaps);
                _bitmaps = null;
                Bitmap[]? result = new Bitmap[request.Second < 0 ? 1 : 2];
                try
                {
                    for (var i = 0; i < result.Length; i++)
                    {
                        var page = i == 0 ? request.First : request.Second;
                        result[i] = await book.RenderAsync(page, request.Width, request.Height, token)
                            .ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                    }

                    if (prefetch)
                    {
                        if (result.Sum(bitmap => (long)bitmap.ByteCount) <= PrefetchBytes)
                        {
                            _prepared = request;
                            _bitmaps = result;
                            result = null;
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
        _online?.Dispose();
        return CloseBookAsync();
    }

    private Task CloseBookAsync() => Task.Run(async () =>
    {
        await _lane.WaitAsync().ConfigureAwait(false);
        try
        {
            Release(_bitmaps);
            _bitmaps = null;
            book.Dispose();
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
