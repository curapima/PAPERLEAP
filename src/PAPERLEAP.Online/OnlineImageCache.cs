using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace PAPERLEAP.Online;

/// <summary>
/// Shared disk + hot-RAM cache. Striped locks coalesce foreground/prefetch downloads
/// without retaining keys; an O(1) in-memory disk index avoids O(N) directory scans on every write.
/// </summary>
public sealed class OnlineImageCache : IDisposable
{
    public const int MaxImageBytes = 32 * 1024 * 1024;
    private const long MaxHotMemoryBytes = 48L * 1024 * 1024;
    private static readonly long TimestampTouchIntervalTicks = TimeSpan.FromSeconds(60).Ticks;

    private readonly string _directory;
    private readonly long _budget;
    private readonly long _memoryBudget;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly SemaphoreSlim _downloads = new(2);
    private readonly SemaphoreSlim _requestStartGate = new(1, 1);
    private readonly object _indexGate = new();
    private readonly Dictionary<string, DateTimeOffset> _cooldowns = new();
    private readonly Dictionary<string, DiskEntry> _diskIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<MemoryEntry> _memoryLru = new();
    private readonly Dictionary<string, LinkedListNode<MemoryEntry>> _memoryMap = new(StringComparer.Ordinal);
    private long _trackedDiskBytes;
    private bool _diskIndexInitialized;
    private long _memoryUsedBytes;
    private DateTimeOffset _lastRequestStarted;
    private static readonly TimeSpan MinimumRequestInterval = TimeSpan.FromMilliseconds(350);

    public string DirectoryPath => _directory;

    private sealed class DiskEntry(long length, long lastWriteTicks)
    {
        public long Length { get; set; } = length;
        public long LastWriteTicks { get; set; } = lastWriteTicks;
    }

    private sealed record MemoryEntry(string Key, byte[] Data);

    private string? OfflinePath(OnlinePage page) => page.OfflineKey is { Length: 64 } key && key.All(Uri.IsHexDigit)
        ? Path.Combine(_directory, "offline", key + ".image")
        : null;

    public bool IsDownloaded(OnlinePage page)
    {
        if (OfflinePath(page) is not { } path) return false;
        var info = new FileInfo(path);
        return info.Exists && info.Length is > 0 and <= MaxImageBytes;
    }

    public async Task SaveOfflineAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken)
    {
        var path = OfflinePath(page) ?? throw new ArgumentException("章节索引缺失，无法保存离线页。");
        var bytes = await GetAsync(sourceId, page, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public void RemoveOffline(IEnumerable<OnlinePage> pages)
    {
        foreach (var page in pages)
        {
            if (OfflinePath(page) is { } path && File.Exists(path))
            {
                File.Delete(path);
            }
        }

        // Offline pages may have been cached in hot RAM under their request hash; clear hot RAM conservatively.
        lock (_indexGate)
        {
            _memoryMap.Clear();
            _memoryLru.Clear();
            _memoryUsedBytes = 0;
        }
    }

    public OnlineImageCache(string directory, HttpMessageHandler? handler = null, long budgetBytes = 1024L * 1024 * 1024)
    {
        _directory = directory;
        _budget = budgetBytes;
        _memoryBudget = Math.Min(MaxHotMemoryBytes, Math.Max(0, budgetBytes));
        Directory.CreateDirectory(directory);
        _client = handler is null ? ComicHttpClient.Create() : new HttpClient(handler);
        _client.Timeout = Timeout.InfiniteTimeSpan;
    }

    public async Task<byte[]> GetAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken)
    {
        if (page.Url.Scheme is not ("https" or "http")) throw new InvalidDataException("图片地址必须是 HTTP 或 HTTPS。");
        var hash = CacheHash(sourceId, page);
        var hex = Convert.ToHexString(hash);
        var fileName = hex + ".image";

        // Fast O(1) hot-memory cache hit for repeated renders (zoom, resize, rapid page flips).
        if (TryGetFromMemory(hex, out var hotBytes))
        {
            return hotBytes!;
        }

        var path = Path.Combine(_directory, fileName);
        var gate = _locks[hash[0] % _locks.Length];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetFromMemory(hex, out hotBytes))
            {
                return hotBytes!;
            }

            if (OfflinePath(page) is { } offline && File.Exists(offline))
            {
                var offlineInfo = new FileInfo(offline);
                if (offlineInfo.Length is > 0 and <= MaxImageBytes)
                {
                    var bytes = await File.ReadAllBytesAsync(offline, cancellationToken).ConfigureAwait(false);
                    PutInMemory(hex, bytes);
                    return bytes;
                }

                try { File.Delete(offline); } catch (IOException) { }
            }

            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                if (info.Length is > 0 and <= MaxImageBytes)
                {
                    var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                    var now = DateTime.UtcNow;
                    if (TouchDiskEntry(fileName, info.Length, now.Ticks))
                    {
                        try { File.SetLastWriteTimeUtc(path, now); } catch (IOException) { }
                    }

                    PutInMemory(hex, bytes);
                    return bytes;
                }

                try { File.Delete(path); } catch (IOException) { }
                RemoveDiskEntry(fileName);
            }

            await _downloads.WaitAsync(cancellationToken).ConfigureAwait(false);
            byte[] data;
            try
            {
                await WaitForRequestStartAsync(cancellationToken).ConfigureAwait(false);
                data = await DownloadAsync(sourceId, page, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _downloads.Release();
            }

            cancellationToken.ThrowIfCancellationRequested();

            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, data, cancellationToken).ConfigureAwait(false);
                File.Move(temp, path, true);
                RecordWriteAndTrimIfNeeded(fileName, data.LongLength, DateTime.UtcNow.Ticks);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); } catch (IOException) { }
                }
            }

            PutInMemory(hex, data);
            return data;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task WaitForRequestStartAsync(CancellationToken cancellationToken)
    {
        await _requestStartGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var elapsed = DateTimeOffset.UtcNow - _lastRequestStarted;
            var delay = MinimumRequestInterval - elapsed;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }

            _lastRequestStarted = DateTimeOffset.UtcNow;
        }
        finally
        {
            _requestStartGate.Release();
        }
    }

    public async Task InvalidateAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken)
    {
        var hash = CacheHash(sourceId, page);
        var hex = Convert.ToHexString(hash);
        var fileName = hex + ".image";
        var gate = _locks[hash[0] % _locks.Length];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            RemoveFromMemory(hex);
            try { File.Delete(Path.Combine(_directory, fileName)); } catch (IOException) { }
            RemoveDiskEntry(fileName);
            if (OfflinePath(page) is { } offline)
            {
                try { File.Delete(offline); } catch (IOException) { }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private bool TryGetFromMemory(string key, out byte[]? data)
    {
        if (_memoryBudget <= 0)
        {
            data = null;
            return false;
        }

        lock (_indexGate)
        {
            if (_memoryMap.TryGetValue(key, out var node))
            {
                if (!ReferenceEquals(_memoryLru.First, node))
                {
                    _memoryLru.Remove(node);
                    _memoryLru.AddFirst(node);
                }

                data = node.Value.Data;
                return true;
            }
        }

        data = null;
        return false;
    }

    private void PutInMemory(string key, byte[] data)
    {
        if (_memoryBudget <= 0 || data.LongLength > _memoryBudget) return;

        lock (_indexGate)
        {
            if (_memoryMap.Remove(key, out var existing))
            {
                _memoryLru.Remove(existing);
                _memoryUsedBytes -= existing.Value.Data.LongLength;
            }

            var node = _memoryLru.AddFirst(new MemoryEntry(key, data));
            _memoryMap[key] = node;
            _memoryUsedBytes += data.LongLength;

            while (_memoryUsedBytes > _memoryBudget && _memoryLru.Last is { } tail)
            {
                _memoryLru.RemoveLast();
                _memoryMap.Remove(tail.Value.Key);
                _memoryUsedBytes -= tail.Value.Data.LongLength;
            }
        }
    }

    private void RemoveFromMemory(string key)
    {
        lock (_indexGate)
        {
            if (_memoryMap.Remove(key, out var existing))
            {
                _memoryLru.Remove(existing);
                _memoryUsedBytes -= existing.Value.Data.LongLength;
            }
        }
    }

    private void EnsureDiskIndexLoadedLocked()
    {
        if (_diskIndexInitialized) return;
        _diskIndexInitialized = true;
        _diskIndex.Clear();
        _trackedDiskBytes = 0;
        try
        {
            foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("*.image", SearchOption.TopDirectoryOnly))
            {
                var length = file.Length;
                _diskIndex[file.Name] = new DiskEntry(length, file.LastWriteTimeUtc.Ticks);
                _trackedDiskBytes += length;
            }
        }
        catch (IOException)
        {
        }
    }

    private bool TouchDiskEntry(string fileName, long length, long nowTicks)
    {
        lock (_indexGate)
        {
            EnsureDiskIndexLoadedLocked();
            if (_diskIndex.TryGetValue(fileName, out var entry))
            {
                var shouldTouchDisk = nowTicks - entry.LastWriteTicks >= TimestampTouchIntervalTicks;
                if (shouldTouchDisk)
                {
                    entry.LastWriteTicks = nowTicks;
                }

                if (entry.Length != length)
                {
                    _trackedDiskBytes += length - entry.Length;
                    entry.Length = length;
                }

                return shouldTouchDisk;
            }

            _diskIndex[fileName] = new DiskEntry(length, nowTicks);
            _trackedDiskBytes += length;
            return true;
        }
    }

    private void RemoveDiskEntry(string fileName)
    {
        lock (_indexGate)
        {
            if (!_diskIndexInitialized) return;
            if (_diskIndex.Remove(fileName, out var removed))
            {
                _trackedDiskBytes -= removed.Length;
            }
        }
    }

    private void RecordWriteAndTrimIfNeeded(string fileName, long length, long nowTicks)
    {
        List<string>? toDelete = null;
        lock (_indexGate)
        {
            EnsureDiskIndexLoadedLocked();
            if (_diskIndex.TryGetValue(fileName, out var existing))
            {
                _trackedDiskBytes -= existing.Length;
                existing.Length = length;
                existing.LastWriteTicks = nowTicks;
                _trackedDiskBytes += length;
            }
            else
            {
                _diskIndex[fileName] = new DiskEntry(length, nowTicks);
                _trackedDiskBytes += length;
            }

            if (_trackedDiskBytes <= _budget)
            {
                return;
            }

            // Only scan the in-memory index when over budget (rare), deleting oldest entries.
            toDelete = new List<string>();
            var ordered = _diskIndex.OrderBy(pair => pair.Value.LastWriteTicks).ToArray();
            foreach (var (name, entry) in ordered)
            {
                if (_trackedDiskBytes <= _budget) break;
                _diskIndex.Remove(name);
                _trackedDiskBytes -= entry.Length;
                toDelete.Add(name);
            }
        }

        foreach (var name in toDelete)
        {
            var hex = Path.GetFileNameWithoutExtension(name);
            RemoveFromMemory(hex);
            try { File.Delete(Path.Combine(_directory, name)); }
            catch (IOException) { }
        }
    }

    private static byte[] CacheHash(string sourceId, OnlinePage page)
    {
        var sb = new StringBuilder(sourceId.Length + page.Url.OriginalString.Length + 64);
        sb.Append(sourceId).Append('\n').Append(page.Url).Append('\n');
        if (page.Headers is { Count: > 0 } headers)
        {
            if (headers.Count == 1)
            {
                foreach (var pair in headers)
                {
                    sb.Append(pair.Key).Append(':').Append(pair.Value);
                }
            }
            else
            {
                var first = true;
                foreach (var pair in headers.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                {
                    if (!first) sb.Append('\n');
                    first = false;
                    sb.Append(pair.Key).Append(':').Append(pair.Value);
                }
            }
        }

        if (page.Encryption is { } cipher)
        {
            sb.Append('\n').Append(cipher.KeyHex).Append(':').Append(cipher.IvHex);
        }

        return SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    private async Task<byte[]> DownloadAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken)
    {
        var cooldownKey = sourceId + "\n" + page.Url.Authority;
        for (var attempt = 0; ; attempt++)
        {
            lock (_indexGate)
            {
                if (_cooldowns.TryGetValue(cooldownKey, out var until) && until > DateTimeOffset.UtcNow)
                {
                    throw new HttpRequestException(
                        $"请求过于频繁，请在 {until.ToLocalTime():HH:mm:ss} 后重试；已缓存的页面仍可阅读。",
                        null,
                        HttpStatusCode.TooManyRequests);
                }
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, page.Url);
                if (page.Headers is { Count: > 0 } headers)
                {
                    foreach (var header in headers)
                    {
                        request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }

                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var until = response.Headers.RetryAfter?.Date
                                ?? DateTimeOffset.UtcNow.Add(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
                    lock (_indexGate) _cooldowns[cooldownKey] = until;
                }

                ThrowForStatus(response);
                var contentLength = response.Content.Headers.ContentLength;
                if (contentLength > MaxImageBytes)
                {
                    throw new InvalidDataException("图片超过 32 MB 限制。");
                }

                var contentType = response.Content.Headers.ContentType?.MediaType;
                if (page.Encryption is null && contentType is not null
                    && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    && contentType != "application/octet-stream")
                {
                    throw new InvalidDataException("漫画源返回了非图片内容，请稍后重试或在原站检查访问状态。");
                }

                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var initialCapacity = contentLength is > 0 and <= MaxImageBytes ? (int)contentLength : 64 * 1024;
                using var buffer = new MemoryStream(initialCapacity);
                var chunk = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    int count;
                    while ((count = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), timeout.Token).ConfigureAwait(false)) > 0)
                    {
                        if (buffer.Length + count > MaxImageBytes)
                        {
                            throw new InvalidDataException("图片超过 32 MB 限制。");
                        }

                        buffer.Write(chunk, 0, count);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunk);
                }

                if (buffer.Length == 0)
                {
                    throw new InvalidDataException("漫画源返回了空图片。");
                }

                var raw = buffer.TryGetBuffer(out var seg) && seg.Offset == 0 && seg.Count == seg.Array!.Length
                    ? seg.Array
                    : buffer.ToArray();
                return DecodeImage(raw, page.Encryption);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt >= 2) throw new HttpRequestException("图片加载超时，请重试。");
            }
            catch (HttpRequestException exception) when (attempt < 2 &&
                (exception.StatusCode is null || (int)exception.StatusCode >= 500))
            {
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
        }
    }

    private static byte[] DecodeImage(byte[] bytes, OnlineImageEncryption? encryption)
    {
        if (encryption is null) return bytes;
        try
        {
            using var aes = Aes.Create();
            aes.Key = Convert.FromHexString(encryption.KeyHex);
            var plain = aes.DecryptCbc(bytes, Convert.FromHexString(encryption.IvHex));
            var text = Encoding.UTF8.GetString(plain);
            var comma = text.IndexOf(',');
            if (comma < 0 || !text.StartsWith("data:image/", StringComparison.Ordinal) || !text[..comma].EndsWith(";base64", StringComparison.Ordinal))
            {
                throw new InvalidDataException("图片解码返回了无效格式。");
            }

            var result = Convert.FromBase64String(text[(comma + 1)..]);
            if (result.Length is 0 or > MaxImageBytes) throw new InvalidDataException("解码图片大小无效。");
            return result;
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException)
        {
            throw new InvalidDataException("图片解码失败，请刷新章节或检查原站账号权限。", e);
        }
    }

    public static void ThrowForStatus(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "漫画源要求登录，请在原站检查账户访问权限。",
            HttpStatusCode.Forbidden => "漫画源拒绝访问，请在原站检查访问状态。",
            HttpStatusCode.PaymentRequired when response.RequestMessage?.RequestUri?.Host is "komiic.com" or "komiic.cc"
                => "Komiic 图片额度已用完。可登录账号提高额度，或等待原站额度重置；已缓存页面仍可阅读。",
            HttpStatusCode.TooManyRequests => "请求过于频繁，漫画源已限流，请稍后重试（不一定是每日额度用完）。",
            _ => $"漫画源请求失败（HTTP {(int)response.StatusCode}）。"
        };
        throw new HttpRequestException(message, null, response.StatusCode);
    }

    public static string DescribeError(Exception exception) => exception switch
    {
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
            => "无法与漫画源建立安全连接，请检查代理线路或切换漫画源线路后重试。",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }
            => "无法解析漫画源地址，请检查网络或 DNS 设置后重试。",
        HttpRequestException { StatusCode: null } => "连接漫画源失败，请检查网络和代理后重试。",
        _ => exception.Message
    };

    public void Dispose() => _client.Dispose();
}
