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

    public OnlineImageCache(string directory, HttpMessageHandler? handler = null, long budgetBytes = 1024L * 1024 * 1024)
    {
        _directory = directory;
        _budget = budgetBytes;
        Directory.CreateDirectory(directory);
        _client = handler is null ? new HttpClient() : new HttpClient(handler);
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
            try { data = await DownloadAsync(page, cancellationToken).ConfigureAwait(false); }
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
            lock (_diskGate) File.Delete(Path.Combine(_directory, Convert.ToHexString(hash) + ".image"));
        }
        finally { gate.Release(); }
    }

    private static byte[] CacheHash(string sourceId, OnlinePage page)
    {
        // Header changes (including a different account) must not reuse another request's cache entry.
        var headers = string.Join("\n", (page.Headers ?? new Dictionary<string, string>())
            .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key}:{p.Value}"));
        return SHA256.HashData(Encoding.UTF8.GetBytes($"{sourceId}\n{page.Url}\n{headers}"));
    }

    private async Task<byte[]> DownloadAsync(OnlinePage page, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, page.Url);
                foreach (var header in page.Headers ?? new Dictionary<string, string>())
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                ThrowForStatus(response);
                if (response.Content.Headers.ContentLength > MaxImageBytes)
                    throw new InvalidDataException("图片超过 32 MB 限制。");
                var contentType = response.Content.Headers.ContentType?.MediaType;
                if (contentType is not null && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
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
                return buffer.ToArray();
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

    public static void ThrowForStatus(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "漫画源要求登录，请在原站检查账户访问权限。",
            HttpStatusCode.Forbidden => "漫画源拒绝访问，请在原站检查访问状态。",
            HttpStatusCode.TooManyRequests => "已达到漫画源的访问额度，请稍后再试。",
            _ => $"漫画源请求失败（HTTP {(int)response.StatusCode}）。"
        };
        throw new HttpRequestException(message, null, response.StatusCode);
    }

    public static string DescribeError(Exception exception) => exception is HttpRequestException { StatusCode: null }
        ? "连接漫画源失败，请检查网络后重试。" : exception.Message;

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
