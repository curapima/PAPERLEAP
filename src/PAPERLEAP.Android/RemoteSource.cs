using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PAPERLEAP.Online;

namespace Paperleap.Mobile;

// The v1 plugin message travels as one HTTPS POST. Never load third-party
// executable code, forward another source's settings or accept private headers.
internal sealed class RemoteSource : IComicSource
{
    private readonly HttpClient _client;
    public string Id { get; }
    public string Name { get; }
    public Uri Website { get; }

    public RemoteSource(string name, string endpoint, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 32 || name.Any(char.IsControl))
            throw new ArgumentException("请填写 1 至 32 字的图源名称。");
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > 2048 || endpoint.Any(char.IsControl) ||
            endpoint.Contains('\\') || !Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length > 0)
            throw new ArgumentException("请填写 HTTPS 接口，不含账号、参数或锚点。");
        Website = uri;
        Name = name.Trim();
        Id = "custom-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));
        _client = handler == null ? ComicHttpClient.Create() : new HttpClient(handler);
        _client.Timeout = TimeSpan.FromSeconds(25);
        _client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
    }

    private async Task<JsonElement> QueryAsync(CancellationToken token, string action, string keyword = "",
        int offset = 0, int limit = 0, string comicId = "", string chapterId = "")
    {
        var json = JsonSerializer.Serialize(new { version = 1, action, keyword, offset, limit, comicId, chapterId });
        if (Encoding.UTF8.GetByteCount(json) > 65536) throw new InvalidDataException("图源请求过长。");
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync(Website, content, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new InvalidDataException($"自定义图源返回 HTTP {(int)response.StatusCode}。");
        using var data = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        return data.RootElement.Clone();
    }

    private static JsonElement.ArrayEnumerator Items(JsonElement root, string name, int max)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var items) ||
            items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > max)
            throw new InvalidDataException("图源响应格式不正确，或条目过多。");
        return items.EnumerateArray();
    }

    private static string Text(JsonElement item, string key, string? fallback = null)
    {
        if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 4096 } text &&
            !text.Any(char.IsControl)) return text;
        return fallback ?? throw new InvalidDataException($"图源缺少有效的 {key} 字段。");
    }

    private static Uri Image(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != "https" || url.UserInfo.Length != 0)
            throw new InvalidDataException("自定义图源仅支持 HTTPS 图片。");
        return url;
    }

    public async Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        var data = await QueryAsync(cancellationToken, "search", keyword, offset, limit).ConfigureAwait(false);
        var books = Items(data, "comics", limit).Select(book =>
        {
            string cover = Text(book, "coverUrl", "");
            return new OnlineComic(Text(book, "id"), Text(book, "title"), cover.Length == 0 ? null : Image(cover).AbsoluteUri);
        }).ToArray();
        return new(books, data.TryGetProperty("hasMore", out var more) && more.ValueKind == JsonValueKind.True);
    }

    public async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        var data = await QueryAsync(cancellationToken, "chapters", comicId: comicId).ConfigureAwait(false);
        return Items(data, "chapters", PageLimits.MaxPages)
            .Select(c => new OnlineChapter(Text(c, "id"), Text(c, "title"), Text(c, "group", "章节")))
            .DistinctBy(c => c.Id).ToArray();
    }

    public async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        var data = await QueryAsync(cancellationToken, "pages", comicId: comicId, chapterId: chapterId).ConfigureAwait(false);
        return Items(data, "pages", PageLimits.MaxPages).Select(p =>
        {
            var id = Text(p, "id");
            var uri = Image(Text(p, "url"));
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (p.TryGetProperty("headers", out var h) && h.ValueKind == JsonValueKind.Object)
            {
                foreach (var header in h.EnumerateObject())
                {
                    if (header.Name.ToLowerInvariant() is not ("referer" or "accept" or "user-agent" or "origin"))
                        throw new InvalidDataException("图源返回了不支持的请求头。");
                    headers[header.Name] = Text(h, header.Name);
                }
            }
            int Dimension(string key) => p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number &&
                v.TryGetInt32(out var n) && n > 0 ? n : 0;
            return new OnlinePage(id, uri, Dimension("width"), Dimension("height"), headers);
        }).ToArray();
    }

    public void Dispose() => _client.Dispose();
}
