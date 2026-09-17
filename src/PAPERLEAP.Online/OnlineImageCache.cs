using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace PAPERLEAP.Online;

/// <summary>Shared disk cache. Striped locks coalesce foreground/prefetch downloads without retaining keys.</summary>
public sealed class OnlineImageCache : IDisposable
{
    public const int MaxImageBytes = 32 * 1024 * 1024;
    private readonly string _directory;
    private readonly long _budget;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private readonly SemaphoreSlim _downloads = new(4);
    private readonly object _diskGate = new();
    private readonly Dictionary<string, DateTimeOffset> _cooldowns = new();
    public string DirectoryPath => _directory;

    private string? OfflinePath(OnlinePage page) => page.OfflineKey is { Length: 64 } key && key.All(Uri.IsHexDigit)
        ? Path.Combine(_directory, "offline", key + ".image") : null;

    public bool IsDownloaded(OnlinePage page)
    {
        lock (_diskGate) return OfflinePath(page) is { } path && File.Exists(path) && new FileInfo(path).Length is > 0 and <= MaxImageBytes;
    }

    public async Task SaveOfflineAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken)
    {
        var path = OfflinePath(page) ?? throw new ArgumentException("章节索引缺失，无法保存离线页。");
        var bytes = await GetAsync(sourceId, page, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_diskGate)
        {
            if (File.Exists(path)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllBytes(temp, bytes); File.Move(temp, path, true); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    public void RemoveOffline(IEnumerable<OnlinePage> pages)
    {
        lock (_diskGate)
            foreach (var page in pages)
                if (OfflinePath(page) is { } path) File.Delete(path);
    }

    public OnlineImageCache(string directory, HttpMessageHandler? handler = null, long budgetBytes = 1024L * 1024 * 1024)
    {
        _directory = directory;
        _budget = budgetBytes;
        Directory.CreateDirectory(directory);
        _client = handler is null ? ComicHttpClient.Create() : new HttpClient(handler);
        _client.Timeout = Timeout.InfiniteTimeSpan;
    }

    public async Task<byte[]> GetAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken)
    {
        if (page.Url.Scheme is not ("https" or "http")) throw new InvalidDataException("图片地址必须是 HTTP 或 HTTPS。");
        var hash = CacheHash(sourceId, page);
        var path = Path.Combine(_directory, Convert.ToHexString(hash) + ".image");
        var gate = _locks[hash[0] % _locks.Length];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_diskGate)
            {
                if (OfflinePath(page) is { } offline && File.Exists(offline))
                {
                    if (new FileInfo(offline).Length is > 0 and <= MaxImageBytes) return File.ReadAllBytes(offline);
                    File.Delete(offline);
                }
                if (File.Exists(path))
                {
                    var info = new FileInfo(path);
                    if (info.Length is > 0 and <= MaxImageBytes)
                    {
                        var bytes = File.ReadAllBytes(path);
                        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                        return bytes;
                    }
                    File.Delete(path);
                }
            }
            await _downloads.WaitAsync(cancellationToken).ConfigureAwait(false);
            byte[] data;
            try { data = await DownloadAsync(sourceId, page, cancellationToken).ConfigureAwait(false); }
            finally { _downloads.Release(); }
            cancellationToken.ThrowIfCancellationRequested();
            lock (_diskGate)
            {
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(temp, data);
                    File.Move(temp, path, true);
                    Trim();
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            return data;
        }
        finally { gate.Release(); }
    }

    public async Task InvalidateAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken)
    {
        var hash = CacheHash(sourceId, page);
        var gate = _locks[hash[0] % _locks.Length];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_diskGate)
            {
                File.Delete(Path.Combine(_directory, Convert.ToHexString(hash) + ".image"));
                if (OfflinePath(page) is { } offline) File.Delete(offline);
            }
        }
        finally { gate.Release(); }
    }

    private static byte[] CacheHash(string sourceId, OnlinePage page)
    {
        // Header changes (including a different account) must not reuse another request's cache entry.
        var headers = string.Join("\n", (page.Headers ?? new Dictionary<string, string>())
            .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key}:{p.Value}"));
        var encryption = page.Encryption is { } cipher ? $"\n{cipher.KeyHex}:{cipher.IvHex}" : "";
        return SHA256.HashData(Encoding.UTF8.GetBytes($"{sourceId}\n{page.Url}\n{headers}{encryption}"));
    }

    private async Task<byte[]> DownloadAsync(string sourceId, OnlinePage page, CancellationToken cancellationToken)
    {
        var cooldownKey = sourceId + "\n" + page.Url.Authority;
        for (var attempt = 0; ; attempt++)
        {
            lock (_diskGate)
                if (_cooldowns.TryGetValue(cooldownKey, out var until) && until > DateTimeOffset.UtcNow)
                    throw new HttpRequestException($"请求过于频繁，请在 {until.ToLocalTime():HH:mm:ss} 后重试；已缓存的页面仍可阅读。", null, HttpStatusCode.TooManyRequests);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, page.Url);
                foreach (var header in page.Headers ?? new Dictionary<string, string>())
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var until = response.Headers.RetryAfter?.Date ?? DateTimeOffset.UtcNow.Add(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1));
                    lock (_diskGate) _cooldowns[cooldownKey] = until;
                }
                ThrowForStatus(response);
                if (response.Content.Headers.ContentLength > MaxImageBytes)
                    throw new InvalidDataException("图片超过 32 MB 限制。");
                var contentType = response.Content.Headers.ContentType?.MediaType;
                if (page.Encryption is null && contentType is not null && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                    && contentType != "application/octet-stream")
                    throw new InvalidDataException("漫画源返回了非图片内容，请稍后重试或在原站检查访问状态。");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var chunk = new byte[64 * 1024];
                int count;
                while ((count = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + count > MaxImageBytes) throw new InvalidDataException("图片超过 32 MB 限制。");
                    buffer.Write(chunk, 0, count);
                }
                if (buffer.Length == 0) throw new InvalidDataException("漫画源返回了空图片。");
                return DecodeImage(buffer.ToArray(), page.Encryption);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt >= 2) throw new HttpRequestException("图片加载超时，请重试。");
            }
            catch (HttpRequestException exception) when (attempt < 2 &&
                (exception.StatusCode is null || (int)exception.StatusCode >= 500)) { }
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
                throw new InvalidDataException("图片解码返回了无效格式。");
            var result = Convert.FromBase64String(text[(comma + 1)..]);
            if (result.Length is 0 or > MaxImageBytes) throw new InvalidDataException("解码图片大小无效。");
            return result;
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException)
        { throw new InvalidDataException("图片解码失败，请刷新章节或检查原站账号权限。", e); }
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

    private void Trim()
    {
        var files = new DirectoryInfo(_directory).GetFiles("*.image").OrderBy(f => f.LastWriteTimeUtc).ToArray();
        var total = files.Sum(f => f.Length);
        foreach (var file in files)
        {
            if (total <= _budget) break;
            try { var length = file.Length; file.Delete(); total -= length; }
            catch (IOException) { }
        }
    }

    public void Dispose() => _client.Dispose();
}
