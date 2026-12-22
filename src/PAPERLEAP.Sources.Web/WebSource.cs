using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Web;

public abstract partial class WebSource : IConfigurableComicSource
{
    protected const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/139.0.0.0 Safari/537.36";
    private readonly HttpClient _client;
    private SourceConnectionSettings _settings;
    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract Uri Website { get; }
    public virtual string AuthorizationScheme => "Bearer";
    public SourceConnectionSettings DefaultSettings { get; }
    public SourceConnectionSettings Settings => Volatile.Read(ref _settings);
    protected virtual bool AllowRedirect(Uri from, Uri to) => from.Authority == to.Authority && from.Scheme == to.Scheme;

    protected WebSource(string endpoint, HttpClient? client)
    {
        DefaultSettings = new SourceConnectionSettings(endpoint).Validate();
        _settings = DefaultSettings;
        _client = client ?? ComicHttpClient.Create();
        _client.Timeout = TimeSpan.FromSeconds(25);
        _client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
    }

    public void Configure(SourceConnectionSettings settings)
    {
        settings = settings.Validate();
        if (settings.Authorization.Length > 0 && !settings.Authorization.Contains(' '))
            settings = settings with { Authorization = AuthorizationScheme + " " + settings.Authorization };
        Volatile.Write(ref _settings, settings);
    }

    protected async Task<string> FetchAsync(SourceConnectionSettings settings, string path, CancellationToken token,
        IReadOnlyDictionary<string, string>? headers = null, string? body = null, Action<Uri>? resolved = null)
    {
        var origin = new Uri(settings.ApiBaseUrl);
        var uri = new Uri(origin, path);
        if (uri.Scheme is not ("http" or "https")) throw new InvalidDataException("无效漫画源地址。");
        for (var redirects = 0; redirects < 4; redirects++)
        {
            using var request = ComicHttpClient.CreateRequest(_client, body is null ? HttpMethod.Get : HttpMethod.Post, uri);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Referer", Website.AbsoluteUri);
            request.Headers.TryAddWithoutValidation("Accept-Language", "zh-TW,zh;q=0.9,en;q=0.5");
            if (uri.Scheme == origin.Scheme && uri.Authority == origin.Authority && settings.Authorization.Length > 0)
                request.Headers.TryAddWithoutValidation("Authorization", settings.Authorization);
            foreach (var header in headers ?? new Dictionary<string, string>())
            {
                request.Headers.Remove(header.Key);
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            if (body is not null) request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            using var response = await _client.SendAsync(request, token).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                var next = new Uri(uri, location);
                if (!AllowRedirect(uri, next))
                    throw new InvalidDataException($"{Name}：站点已跳转，请在源设置更新地址或访问原站确认线路。");
                uri = next;
                continue;
            }
            OnlineImageCache.ThrowForStatus(response);
            var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            if (text.Contains("cf-chl-", StringComparison.Ordinal) || text.Contains("<title>Just a moment", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{Name}：原站要求浏览器验证，当前线路暂不可用，请访问原站或切换线路。");
            resolved?.Invoke(uri);
            return text;
        }
        throw new InvalidDataException($"{Name}：站点重定向过多。");
    }

    protected async Task<JsonElement> JsonAsync(SourceConnectionSettings settings, string path, CancellationToken token,
        IReadOnlyDictionary<string, string>? headers = null, string? body = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(await FetchAsync(settings, path, token, headers, body).ConfigureAwait(false));
            return doc.RootElement.Clone();
        }
        catch (JsonException e) { throw new InvalidDataException($"{Name}：原站接口格式已变化或要求验证。", e); }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"url\(['""]?([^)'""]+)")]
    private static partial Regex BackgroundUrlRegex();

    protected static IDocument Html(string html) => new HtmlParser().ParseDocument(html);
    protected static string Text(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var v) ? v.ToString() : "";
    protected static int Number(JsonElement value, string key, int fallback = 0) => int.TryParse(Text(value, key), out var n) ? n : fallback;
    protected static JsonElement Required(JsonElement value, string key) => value.TryGetProperty(key, out var v) ? v : throw new InvalidDataException($"漫画源缺少字段 {key}。");
    protected static string Escape(string value) => Uri.EscapeDataString(value);
    protected static string Attr(IElement? element, string name) => element?.GetAttribute(name)?.Trim() ?? "";
    protected static string Clean(string? text) => WhitespaceRegex().Replace(text ?? "", " ").Trim();
    protected static string Absolute(string root, string path) => string.IsNullOrWhiteSpace(path) ? "" : new Uri(new Uri(root), path).AbsoluteUri;
    protected static string Relative(string root, string path)
    {
        var origin = new Uri(root);
        var url = new Uri(origin, path);
        if (url.Host != origin.Host) throw new InvalidDataException("原站返回了其他站点的漫画链接。");
        return url.PathAndQuery;
    }
    protected static string Cover(IElement card, string root)
    {
        var img = card.QuerySelector("img, amp-img");
        var path = Attr(img, "data-src");
        if (path.Length == 0) path = Attr(img, "src");
        if (path.Length == 0)
            path = BackgroundUrlRegex().Match(Attr(card.QuerySelector(".mh-cover"), "style")).Groups[1].Value;
        return Absolute(root, path);
    }
    protected static OnlinePage Page(string id, string url, Uri referer) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            ? new(id, uri, 0, 0, new Dictionary<string, string> { ["Referer"] = referer.AbsoluteUri, ["User-Agent"] = UserAgent })
            : throw new InvalidDataException("原站返回了无效图片地址。");
    protected IReadOnlyList<OnlinePage> Pages(IEnumerable<string> urls, Uri? referer = null)
    {
        var pages = urls.Select((u, i) => Page(i.ToString(CultureInfo.InvariantCulture), u, referer ?? Website)).ToArray();
        if (pages.Length == 0) throw new InvalidDataException($"{Name}：没有可读取的图片，请在原站确认章节权限或更新图源。");
        return pages;
    }
    protected static IReadOnlyList<OnlineChapter> Chapters(IEnumerable<OnlineChapter> chapters)
    {
        var result = chapters.DistinctBy(c => c.Id).ToArray();
        if (result.Length == 0) throw new InvalidDataException("未找到可读目录，请在原站检查作品状态或阅读权限。");
        return result;
    }

    // Site pages have different sizes; consume real counts instead of assuming the UI's batch size.
    protected async Task<ComicSearchResult> SliceAsync(int offset, int limit,
        Func<int, Task<ComicSearchResult>> getPage, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        limit = Math.Clamp(limit, 1, 50);
        var result = new List<OnlineComic>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= 200; page++)
        {
            token.ThrowIfCancellationRequested();
            var batch = await getPage(page).ConfigureAwait(false);
            var fresh = batch.Comics.Where(c => seen.Add(c.Id)).ToArray();
            foreach (var comic in fresh)
            {
                if (offset > 0) { offset--; continue; }
                if (result.Count == limit) return new(result, true);
                result.Add(comic);
            }
            if (!batch.HasMore || fresh.Length == 0) return new(result, false);
            if (result.Count == limit) return new(result, true);
        }
        throw new InvalidDataException("原站分页超出支持范围，请缩小搜索范围。");
    }
    public abstract Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken);
    public abstract Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken);
    public abstract Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken);
    public void Dispose() => _client.Dispose();
}
