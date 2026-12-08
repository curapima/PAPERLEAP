using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PAPERLEAP.Online;

/// <summary>Cache-first chapter indexes. Encrypt headers and signed URLs for the current Windows user.</summary>
public sealed class OnlineContentStore(OnlineImageCache cache)
{
    private readonly string _directory = Path.Combine(cache.DirectoryPath, "indexes");
    private readonly ConcurrentDictionary<string, object> _memoryCache = new(StringComparer.Ordinal);

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string Scope(IComicSource source, string comicId) => Hash(JsonSerializer.Serialize(new
    {
        source.Id,
        comicId,
        connection = (source as IConfigurableComicSource)?.Settings
    }));

    public async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(
        IComicSource source,
        string comicId,
        CancellationToken token,
        bool refresh = false)
    {
        var key = Scope(source, comicId) + ".chapters";
        token.ThrowIfCancellationRequested();
        if (!refresh && await ReadAsync<OnlineChapter[]>(key, token).ConfigureAwait(false) is { } saved)
        {
            return saved;
        }

        var chapters = (await source.GetChaptersAsync(comicId, token).ConfigureAwait(false)).ToArray();
        await WriteAsync(key, chapters, token).ConfigureAwait(false);
        return chapters;
    }

    public async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(
        IComicSource source,
        string comicId,
        string chapterId,
        CancellationToken token,
        bool refresh = false)
    {
        var scope = Scope(source, comicId);
        var key = Hash(scope + "\n" + chapterId) + ".pages";
        token.ThrowIfCancellationRequested();
        if (!refresh && await ReadAsync<OnlinePage[]>(key, token).ConfigureAwait(false) is { Length: > 0 } saved)
        {
            return saved;
        }

        var pages = await source.GetPagesAsync(comicId, chapterId, token).ConfigureAwait(false);
        if (pages.Count == 0) throw new InvalidDataException("这个章节暂时没有可读取的页面。");
        var indexed = pages.Select((page, index) => page with { OfflineKey = Hash(key + "\n" + page.Id + "\n" + index) }).ToArray();
        await WriteAsync(key, indexed, token).ConfigureAwait(false);
        return indexed;
    }

    public async Task<IReadOnlyList<OnlinePage>> ReadCachedPagesAsync(
        IComicSource source,
        string comicId,
        string chapterId,
        CancellationToken token) =>
        await ReadAsync<OnlinePage[]>(Hash(Scope(source, comicId) + "\n" + chapterId) + ".pages", token)
            .ConfigureAwait(false) ?? [];

    public async Task DownloadChapterAsync(
        IComicSource source,
        string comicId,
        string chapterId,
        IProgress<(int Saved, int Total)>? progress,
        CancellationToken token)
    {
        var pages = await GetPagesAsync(source, comicId, chapterId, token).ConfigureAwait(false);
        var saved = pages.Count(cache.IsDownloaded);
        progress?.Report((saved, pages.Count));
        foreach (var page in pages)
        {
            token.ThrowIfCancellationRequested();
            if (cache.IsDownloaded(page)) continue;
            await cache.SaveOfflineAsync(source.Id, page, token).ConfigureAwait(false);
            progress?.Report((++saved, pages.Count));
        }
    }

    public async Task PrefetchChapterImagesAsync(
        IComicSource source,
        string comicId,
        string chapterId,
        CancellationToken token)
    {
        var pages = await GetPagesAsync(source, comicId, chapterId, token).ConfigureAwait(false);
        await PrefetchPagesAsync(source.Id, pages, token).ConfigureAwait(false);
    }

    public async Task PrefetchPagesAsync(
        string sourceId,
        IReadOnlyList<OnlinePage> pages,
        CancellationToken token)
    {
        foreach (var page in pages)
        {
            token.ThrowIfCancellationRequested();
            await cache.GetAsync(sourceId, page, token).ConfigureAwait(false);
        }
    }

    private async Task<T?> ReadAsync<T>(string key, CancellationToken token) where T : class
    {
        if (_memoryCache.TryGetValue(key, out var cached) && cached is T typed)
        {
            return typed;
        }

        var path = Path.Combine(_directory, key);
        if (!File.Exists(path)) return default;
        try
        {
            var encrypted = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            var plain = ProtectedData.Unprotect(encrypted, Encoding.UTF8.GetBytes(key), DataProtectionScope.CurrentUser);
            try
            {
                var value = JsonSerializer.Deserialize<T>(plain);
                if (value is not null)
                {
                    _memoryCache[key] = value;
                }

                return value;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException or FileNotFoundException)
        {
            return default;
        }
    }

    private async Task WriteAsync<T>(string key, T value, CancellationToken token) where T : class
    {
        Directory.CreateDirectory(_directory);
        var plain = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[] encrypted;
        try
        {
            encrypted = ProtectedData.Protect(plain, Encoding.UTF8.GetBytes(key), DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        var path = Path.Combine(_directory, key);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, encrypted, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
            _memoryCache[key] = value;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
