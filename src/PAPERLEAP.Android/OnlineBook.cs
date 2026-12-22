using Android.App;
using Android.Content;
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
    private const int CoverCacheCapacity = 64;

    internal static volatile IComicSource[] Sources =
    [
        new KomiicChinaSource(), new KomiicSource(),
        new CopyMangaSource(ComicHttpClient.Create()), new ZaimanhuaSource(ComicHttpClient.Create()),
        .. WebSources.Create(), .. OnlineBrowser.LoadCustom()
    ];

    private static readonly Lazy<(long BitmapBudget, long HotRamBudget)> Budgets = new(ComputeMemoryBudgets);

    private static readonly Lazy<OnlineImageCache> Images = new(() => new OnlineImageCache(
        Path.Combine(Android.App.Application.Context.CacheDir!.AbsolutePath, "online"),
        budgetBytes: 384L * 1024 * 1024,
        maxDownloads: 12,
        maxBackground: 8,
        prefetchIntervalMs: 15,
        hotMemoryBudgetBytes: Budgets.Value.HotRamBudget,
        writeThrough: false));

    private static readonly object CoverGate = new();
    private static readonly LinkedList<(string Key, Bitmap Bitmap)> CoverLru = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, Bitmap Bitmap)>> CoverMap = new(StringComparer.Ordinal);

    public int Count => pages.Count;

    private static (long BitmapBudget, long HotRamBudget) ComputeMemoryBudgets()
    {
        try
        {
            if (Android.App.Application.Context.GetSystemService(Context.ActivityService) is ActivityManager manager)
            {
                using var info = new ActivityManager.MemoryInfo();
                manager.GetMemoryInfo(info);
                if (manager.IsLowRamDevice || info.TotalMem < 3L * 1024 * 1024 * 1024)
                    return (64L * 1024 * 1024, 32L * 1024 * 1024);
                if (info.TotalMem >= 6L * 1024 * 1024 * 1024)
                    return (192L * 1024 * 1024, 96L * 1024 * 1024);
            }
        }
        catch (Exception) { /* Fall back to balanced defaults. */ }
        return (128L * 1024 * 1024, 64L * 1024 * 1024);
    }

    internal static void WarmCache() => _ = Task.Run(() => Images.Value.WarmIndex());

    internal static void TrimMemory()
    {
        if (Images.IsValueCreated) Images.Value.TrimMemory();
        lock (CoverGate)
        {
            CoverMap.Clear();
            CoverLru.Clear();
        }
        LocalBook.TrimDecodeBuffers();
    }

    // Bound speculative native bitmaps separately from the shared encoded image cache.
    // Metered sources keep a conservative window to protect daily quotas; unmetered CDNs
    // overlap deeper HTTP/2 prefetches and keep more decoded pages warm for 0ms turns.
    internal OnlineReader<DecodedPage> CreateReader(Action? onPageReady = null) =>
        new(Count, hasImageQuota, FetchAsync, DecodePageAsync, page => page.ByteCount,
            Budgets.Value.BitmapBudget,
            maxBackground: hasImageQuota ? 2 : 6,
            ahead: hasImageQuota ? 2 : 10,
            decodeAhead: hasImageQuota ? 2 : 5,
            recentCapacity: hasImageQuota ? 12 : 16,
            onPageReady: onPageReady);

    internal static Task PrefetchAsync(string scope, OnlinePage page, CancellationToken token) =>
        Images.Value.GetAsync(scope, page, OnlineImagePriority.Prefetch, token);

    internal static Task WarmPageAsync(string scope, OnlinePage page, CancellationToken token) =>
        Images.Value.GetAsync(scope, page, OnlineImagePriority.Visible, token);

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
        return await DecodeBitmapAsync(index, data, width, height, token).ConfigureAwait(false);
    }

    private async Task<DecodedPage> DecodePageAsync(int index, byte[] data, int width, int height, CancellationToken token)
    {
        var bitmap = await DecodeBitmapAsync(index, data, width, height, token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            // Measure white edges once on the decode thread so portrait page turns are instant.
            return DecodedPage.FromBitmap(bitmap);
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private async Task<Bitmap> DecodeBitmapAsync(int index, byte[] data, int width, int height, CancellationToken token)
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

    internal static Bitmap? TryGetCachedCover(BookEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.CoverUrl)) return null;
        var key = $"{entry.Source}:{entry.CoverUrl}";
        lock (CoverGate)
        {
            if (!CoverMap.TryGetValue(key, out var node)) return null;
            if (!ReferenceEquals(CoverLru.First, node))
            {
                CoverLru.Remove(node);
                CoverLru.AddFirst(node);
            }
            return node.Value.Bitmap;
        }
    }

    private static void CacheCover(string key, Bitmap bitmap)
    {
        lock (CoverGate)
        {
            if (CoverMap.Remove(key, out var existing)) CoverLru.Remove(existing);
            var node = CoverLru.AddFirst((key, bitmap));
            CoverMap[key] = node;
            while (CoverLru.Count > CoverCacheCapacity && CoverLru.Last is { } tail)
            {
                CoverLru.RemoveLast();
                CoverMap.Remove(tail.Value.Key);
            }
        }
    }

    internal static async Task<Bitmap?> CoverAsync(BookEntry entry, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(entry.CoverUrl) ||
            Sources.FirstOrDefault(s => s.Id == entry.Source) is not { } source ||
            !Uri.TryCreate(source.Website, entry.CoverUrl, out var uri))
            return null;

        if (TryGetCachedCover(entry) is { } cached) return cached;

        await SourceProfiles.Ready.ConfigureAwait(false);
        var scope = AccountSettings.CacheScope(source);
        var cacheKey = $"{entry.Source}:{entry.CoverUrl}";
        foreach (var cover in AccountSettings.CoverRoutes(source.Id, uri))
        {
            if (token.IsCancellationRequested) break;
            var page = new OnlinePage("cover", cover, 256, 360,
                new Dictionary<string, string> { ["Referer"] = source.Website.AbsoluteUri });
            try
            {
                var data = await Images.Value.GetAsync(scope, page, OnlineImagePriority.Prefetch, token)
                    .ConfigureAwait(false);
                var bitmap = await Task.Run(() =>
                {
                    var decoded = LocalBook.Decode(data, 256, 360);
                    decoded.PrepareToDraw();
                    return decoded;
                }, token).ConfigureAwait(false);
                CacheCover(cacheKey, bitmap);
                return bitmap;
            }
            catch (Exception) { /* Keep the generated jacket if no cover is available. */ }
        }
        return null;
    }

    public void Dispose() { }
}
