using Android.Graphics;
using PAPERLEAP.Online;
using PAPERLEAP.Sources.CopyManga;
using PAPERLEAP.Sources.Komiic;
using PAPERLEAP.Sources.Web;
using PAPERLEAP.Sources.Zaimanhua;
using Path = System.IO.Path;

namespace Paperleap.Mobile;

// Cache and HTTP connections belong to the process. No Activity is held when a chapter closes.
internal sealed class OnlineBook(string sourceId, IReadOnlyList<OnlinePage> pages, bool hasImageQuota) : IBook
{
    internal static volatile IComicSource[] Sources =
    [
        new KomiicChinaSource(), new KomiicSource(),
        new CopyMangaSource(ComicHttpClient.Create()), new ZaimanhuaSource(ComicHttpClient.Create()),
        .. WebSources.Create(), .. OnlineBrowser.LoadCustom()
    ];

    private static readonly Lazy<OnlineImageCache> Images = new(() => new OnlineImageCache(
        Path.Combine(Android.App.Application.Context.CacheDir!.AbsolutePath, "online"),
        budgetBytes: 192L * 1024 * 1024));

    public int Count => pages.Count;

    // Bound speculative native bitmaps separately from the shared encoded image cache.
    internal OnlineReader<Bitmap> CreateReader() =>
        new(Count, hasImageQuota, FetchAsync, DecodeAsync, bitmap => bitmap.ByteCount, 48L * 1024 * 1024);

    internal static Task PrefetchAsync(string scope, OnlinePage page, CancellationToken token) =>
        Images.Value.GetAsync(scope, page, OnlineImagePriority.Prefetch, token);

    private Task<byte[]> FetchAsync(int index, OnlineImagePriority priority, CancellationToken token,
        CancellationToken promotion = default) =>
        Images.Value.GetAsync(sourceId, pages[index], priority, token, promotion);

    internal static async Task<byte[]> DownloadAsync(string scope, OnlinePage page, CancellationToken token)
    {
        var bytes = await Images.Value.GetAsync(scope, page, OnlineImagePriority.Standard, token).ConfigureAwait(false);
        try
        {
            using var preview = LocalBook.Decode(bytes, 120, 180);
            return bytes;
        }
        catch (InvalidDataException)
        {
            await Images.Value.InvalidateAsync(scope, page, token).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<Bitmap> RenderAsync(int index, int width, int height, CancellationToken token)
    {
        var data = await FetchAsync(index, OnlineImagePriority.Visible, token).ConfigureAwait(false);
        return await DecodeAsync(index, data, width, height, token).ConfigureAwait(false);
    }

    private async Task<Bitmap> DecodeAsync(int index, byte[] data, int width, int height, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var bitmap = LocalBook.Decode(data, width, height);
            try
            {
                token.ThrowIfCancellationRequested();
                bitmap.PrepareToDraw();
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }
        catch (InvalidDataException)
        {
            await Images.Value.InvalidateAsync(sourceId, pages[index], token).ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<Bitmap?> CoverAsync(BookEntry entry, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(entry.CoverUrl) ||
            Sources.FirstOrDefault(s => s.Id == entry.Source) is not { } source ||
            !Uri.TryCreate(source.Website, entry.CoverUrl, out var uri))
            return null;

        await SourceProfiles.Ready.ConfigureAwait(false);
        var scope = AccountSettings.CacheScope(source);
        foreach (var cover in AccountSettings.CoverRoutes(source.Id, uri))
        {
            if (token.IsCancellationRequested) break;
            var page = new OnlinePage("cover", cover, 256, 360,
                new Dictionary<string, string> { ["Referer"] = source.Website.AbsoluteUri });
            try
            {
                var data = await Images.Value.GetAsync(scope, page, OnlineImagePriority.Prefetch, token)
                    .ConfigureAwait(false);
                return await Task.Run(() => LocalBook.Decode(data, 256, 360), token).ConfigureAwait(false);
            }
            catch (Exception) { /* Keep the generated jacket if no cover is available. */ }
        }
        return null;
    }

    public void Dispose() { }
}
