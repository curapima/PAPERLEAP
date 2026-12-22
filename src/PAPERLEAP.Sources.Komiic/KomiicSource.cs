using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PAPERLEAP.Online;

namespace PAPERLEAP.Sources.Komiic;

public class KomiicSource : IAccountComicSource
{
    private readonly HttpClient _client;
    private SourceConnectionSettings _settings = null!;
    public SourceConnectionSettings DefaultSettings => new(Website.AbsoluteUri);
    public SourceConnectionSettings Settings => Volatile.Read(ref _settings);
    public string AuthorizationScheme => "Cookie";

    public void Configure(SourceConnectionSettings settings)
        => Volatile.Write(ref _settings, NormalizeSettings(settings));

    private SourceConnectionSettings NormalizeSettings(SourceConnectionSettings settings)
    {
        settings = settings.Validate();
        if (settings.ApiBaseUrl != Website.AbsoluteUri)
            throw new ArgumentException("Komiic 登录信息仅允许发送到此源的原站地址；切换地区请选择另一个 Komiic 源。");
        var value = settings.Authorization;
        const string prefix = "komiic-access-token=";
        if (value.StartsWith(prefix, StringComparison.Ordinal)) value = value[prefix.Length..];
        if (value.Length > 0 && value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '-' and not '_'))
            throw new ArgumentException("请只粘贴 komiic-access-token 的值，不要粘贴整段 Cookie 或其他账号信息。");
        return settings with { Authorization = value };
    }

    private string? Cookie => Settings.Authorization.Length == 0 ? null : "komiic-access-token=" + Settings.Authorization;

    public async Task<SourceConnectionSettings> LoginAsync(string email, string password, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
            throw new ArgumentException("请输入 Komiic 邮箱和密码。");
        using var request = ComicHttpClient.CreateRequest(_client, HttpMethod.Post, new Uri(Website, "api/login"));
        request.Content = JsonContent.Create(new { email = email.Trim(), password });
        using var response = await _client.SendAsync(request, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Komiic 登录失败，请检查邮箱、密码及邮箱验证状态（HTTP " + (int)response.StatusCode + "）。", null, response.StatusCode);
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies))
        {
            // Komiic clears older host/domain cookies before issuing the new token.
            // Apply every header in order, respecting domain, path and expiration.
            var cookieJar = new CookieContainer();
            var loginUri = new Uri(Website, "api/login");
            try
            {
                foreach (var header in cookies) cookieJar.SetCookies(loginUri, header);
            }
            catch (CookieException)
            { throw new InvalidDataException("原站返回的登录 Cookie 格式异常，请稍后重试。"); }
            var cookie = cookieJar.GetCookies(new Uri(Website, "api/query"))["komiic-access-token"];
            if (cookie is { Expired: false, Value.Length: > 0 })
                return NormalizeSettings(DefaultSettings with { Authorization = cookie.Value });
        }
        throw new InvalidDataException("原站未返回登录凭据，请在浏览器登录后导入 komiic-access-token。");
    }

    public async Task<SourceImageQuota> GetQuotaAsync(SourceConnectionSettings settings, CancellationToken token)
    {
        settings = NormalizeSettings(settings);
        using var request = ComicHttpClient.CreateRequest(_client, HttpMethod.Post, new Uri(Website, "api/query"));
        request.Content = JsonContent.Create(new { operationName = "getImageLimit", variables = new { },
            query = "query getImageLimit { getImageLimit { limit usage resetInSeconds } }" });
        if (settings.Authorization.Length > 0)
            request.Headers.Add("Cookie", "komiic-access-token=" + settings.Authorization);
        using var response = await _client.SendAsync(request, token).ConfigureAwait(false);
        OnlineImageCache.ThrowForStatus(response);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("getImageLimit", out var quota) || quota.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("无法读取账户额度，请重新登录或在原站查看。");
        static int Number(JsonElement value, string name) => int.TryParse(Text(value, name),
            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number) && number >= 0
            ? number : throw new InvalidDataException("Komiic 额度数据格式异常。");
        return new(Number(quota, "limit"), Number(quota, "usage"), Number(quota, "resetInSeconds"));
    }
    public string Id { get; }
    public string Name { get; }
    public Uri Website { get; }
    public KomiicSource() : this(ComicHttpClient.Create()) { }
    public KomiicSource(HttpClient client)
        : this(client, "komiic", "Komiic", new Uri("https://komiic.com/")) { }

    protected KomiicSource(HttpClient client, string id, string name, Uri website)
    {
        Id = id;
        Name = name;
        Website = website;
        _settings = DefaultSettings;
        _client = client;
        _client.BaseAddress = Website;
        _client.Timeout = TimeSpan.FromSeconds(20);
        _client.DefaultRequestHeaders.Referrer = Website;
    }

    public async Task<ComicSearchResult> SearchAsync(string keyword, int offset, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        limit = Math.Clamp(limit, 1, 50);
        if (string.IsNullOrWhiteSpace(keyword))
        {
            using var result = await QueryAsync("hotComics",
                "query hotComics($pagination: Pagination!) { hotComics(pagination: $pagination) { id title imageUrl } }",
                new { pagination = new { offset, limit, orderBy = "MONTH_VIEWS", asc = false } }, cancellationToken).ConfigureAwait(false);
            var comics = ReadComics(result.RootElement.GetProperty("data").GetProperty("hotComics"));
            return new(comics, comics.Length == limit);
        }
        using var search = await QueryAsync("searchComicAndAuthorQuery",
            "query searchComicAndAuthorQuery($keyword: String!) { searchComicsAndAuthors(keyword: $keyword) { comics { id title imageUrl } } }",
            new { keyword = keyword.Trim() }, cancellationToken).ConfigureAwait(false);
        var matches = ReadComics(search.RootElement.GetProperty("data").GetProperty("searchComicsAndAuthors").GetProperty("comics"));
        return new(matches.Skip(offset).Take(limit).ToArray(), matches.Length > offset + limit);
    }

    public async Task<IReadOnlyList<OnlineChapter>> GetChaptersAsync(string comicId, CancellationToken cancellationToken)
    {
        using var result = await QueryAsync("chapterByComicId",
            "query chapterByComicId($comicId: ID!) { chaptersByComicId(comicId: $comicId) { id serial type } }",
            new { comicId }, cancellationToken).ConfigureAwait(false);
        return result.RootElement.GetProperty("data").GetProperty("chaptersByComicId").EnumerateArray()
            .Select(c => new { Id = Text(c, "id"), Serial = Text(c, "serial"), Type = Text(c, "type") })
            .OrderBy(c => c.Type == "chapter" ? 0 : 1)
            .ThenBy(c => decimal.TryParse(c.Serial, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var serial) ? serial : decimal.MaxValue)
            .ThenBy(c => c.Serial, StringComparer.Ordinal)
            .Select(c => new OnlineChapter(c.Id, $"第 {c.Serial} {(c.Type == "book" ? "卷" : "话")}", c.Type)).ToArray();
    }

    public async Task<IReadOnlyList<OnlinePage>> GetPagesAsync(string comicId, string chapterId, CancellationToken cancellationToken)
    {
        using var result = await QueryAsync("imagesByChapterId",
            "query imagesByChapterId($chapterId: ID!) { imagesByChapterId(chapterId: $chapterId) { id kid width height } }",
            new { chapterId }, cancellationToken).ConfigureAwait(false);
        var headers = new Dictionary<string, string>
        {
            ["Referer"] = $"{Website}comic/{Uri.EscapeDataString(comicId)}/chapter/{Uri.EscapeDataString(chapterId)}"
        };
        if (Cookie is { } cookie) headers["Cookie"] = cookie;
        var pages = result.RootElement.GetProperty("data").GetProperty("imagesByChapterId").EnumerateArray()
            .Select(p => new OnlinePage(Text(p, "id"), new Uri(Website, "api/image/" + Uri.EscapeDataString(Text(p, "kid"))),
                p.GetProperty("width").GetInt32(), p.GetProperty("height").GetInt32(), headers)).ToArray();
        if (pages.Length == 0) throw new InvalidDataException("这个章节暂时没有可读取的页面。");
        return pages;
    }

    private async Task<JsonDocument> QueryAsync(string operationName, string query, object variables, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await QueryOnceAsync(operationName, query, variables, cancellationToken).ConfigureAwait(false); }
            catch (HttpRequestException exception) when (attempt < 2 &&
                (exception.StatusCode is null || (int)exception.StatusCode >= 500))
            { await Task.Delay(500 * (attempt + 1), cancellationToken).ConfigureAwait(false); }
        }
    }

    private async Task<JsonDocument> QueryOnceAsync(string operationName, string query, object variables, CancellationToken cancellationToken)
    {
        try
        {
            using var request = ComicHttpClient.CreateRequest(_client, HttpMethod.Post, "api/query");
            request.Content = JsonContent.Create(new { operationName, query, variables });
            if (Cookie is { } cookie) request.Headers.Add("Cookie", cookie);
            using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            OnlineImageCache.ThrowForStatus(response);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (json.RootElement.TryGetProperty("errors", out var errors) && errors.GetArrayLength() > 0)
            {
                var message = string.Join("；", errors.EnumerateArray().Select(e => Text(e, "message")));
                json.Dispose();
                throw new InvalidDataException("Komiic：" + message);
            }
            if (!json.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                json.Dispose();
                throw new InvalidDataException("Komiic 未返回有效数据。");
            }
            return json;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { throw new HttpRequestException("连接 Komiic 超时，请重试。"); }
        catch (JsonException exception)
        { throw new InvalidDataException("Komiic 返回格式异常，请稍后重试。", exception); }
    }

    private static OnlineComic[] ReadComics(JsonElement array) => array.ValueKind == JsonValueKind.Null ? [] :
        array.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object)
            .Select(c => new OnlineComic(Text(c, "id"), Text(c, "title"), Text(c, "imageUrl"))).ToArray();
    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ToString() : "";
    public void Dispose() => _client.Dispose();
}
