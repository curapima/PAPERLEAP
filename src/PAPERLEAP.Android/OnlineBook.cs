using Android.Graphics;
using PAPERLEAP.Online;
using PAPERLEAP.Sources.CopyManga;
using PAPERLEAP.Sources.Komiic;
using PAPERLEAP.Sources.Web;
using PAPERLEAP.Sources.Zaimanhua;
using Path = System.IO.Path;

namespace Paperleap.Mobile;

// Cache and HTTP connections belong to the process. No Activity is held when a chapter closes.
internal sealed class OnlineBook(string sourceId, IReadOnlyList<OnlinePage> pages) : IBook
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
        var page = pages[index];
        var data = await Images.Value.GetAsync(sourceId, page, OnlineImagePriority.Visible, token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        try
        {
            return LocalBook.Decode(data, width, height);
        }
        catch (InvalidDataException)
        {
            await Images.Value.InvalidateAsync(sourceId, page, token).ConfigureAwait(false);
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
